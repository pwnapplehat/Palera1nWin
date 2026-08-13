# ==========================================================================
#  palera1n  (Windows launcher)
#
#  Runs the REAL Linux palera1n inside WSL2 and bridges your iPhone/iPad over
#  USB/IP (usbipd-win) so checkm8 can talk to the device. Everything after the
#  launcher's own flags is forwarded verbatim to palera1n.
#
#  Launcher flags (consumed here, NOT passed to palera1n):
#     --list                 List detected Apple USB devices and exit
#     --distro <name>        WSL distro to use (default: auto-detect)
#     --busid  <b-id>        Force a specific usbipd BUSID (e.g. 1-3)
#     --no-attach            Do not bind/attach USB; just run palera1n as-is
#     --keep-shared          Do not unbind the device from usbipd on exit
#     --yes                  Skip the "hand device to WSL" confirmation
#     --gui-dfu-prompt       GUI mode: hold DFU Enter until signal file is written after dialog OK
#     --native-pwn           Run Windows-native gaster checkm8 first, then
#                            continue in WSL with fake-checkra1n (skip race)
#     --skip-fake-checkra1n  Do not auto-inject -i fake-checkra1n.sh
#     --wsl-help             Show this help
#
#  Examples:
#     .\palera1n.ps1 -l            # rootless jailbreak (default)
#     .\palera1n.ps1 -f            # rootful jailbreak
#     .\palera1n.ps1 --list        # just show what's connected
#     .\palera1n.ps1 -I            # device info
#     .\palera1n.ps1 --native-pwn -l   # gaster pwn + WSL payloads
# ==========================================================================
# Capture args BEFORE StrictMode / param binding.
# PowerShell maps -D to -Debug when a param()/CmdletBinding is present, which
# would swallow palera1n's DFU-helper flag. Use $args instead.
$Argv = @($args)
if ($Argv.Count -gt 0 -and $Argv[0] -eq '--') {
  if ($Argv.Count -eq 1) { $Argv = @() }
  else { $Argv = @($Argv[1..($Argv.Count - 1)]) }
}

. (Join-Path $PSScriptRoot 'lib.ps1')

# ---- split launcher flags from palera1n passthrough args -----------------
$Distro      = $null
$ForceBusId  = $null
$DoList       = $false
$NoAttach     = $false
$KeepShared   = $false
$AssumeYes    = $false
$NativePwn    = $false
$SkipFakeC1   = $false
$GuiDfuPrompt = $false
$PalArgs      = @()

for ($i = 0; $i -lt $Argv.Count; $i++) {
  switch -Regex ($Argv[$i]) {
    '^--list$'        { $DoList     = $true; continue }
    '^--no-attach$'   { $NoAttach   = $true; continue }
    '^--keep-shared$' { $KeepShared = $true; continue }
    '^--yes$'         { $AssumeYes  = $true; continue }
    '^--gui-dfu-prompt$' { $GuiDfuPrompt = $true; continue }
    '^--dfu-auto-enter$' { $GuiDfuPrompt = $true; continue } # legacy alias
    '^--native-pwn$'  { $NativePwn  = $true; continue }
    '^--skip-fake-checkra1n$' { $SkipFakeC1 = $true; continue }
    '^--wsl-help$'    { Get-Content $PSCommandPath | Select-String -Pattern '^#' | ForEach-Object { $_.Line -replace '^#\s?','' } | Select-Object -First 30 | Out-Host; exit 0 }
    '^--distro$'      { $i++; $Distro     = $Argv[$i]; continue }
    '^--busid$'       { $i++; $ForceBusId = $Argv[$i]; continue }
    default           { $PalArgs += $Argv[$i] }
  }
}

function Test-DevicePwnedDfu {
  $dfu = Get-PnpDevice -ErrorAction SilentlyContinue |
    Where-Object { $_.InstanceId -match 'VID_05AC&PID_1227' -and $_.Status -eq 'OK' } |
    Select-Object -First 1
  return [bool]($dfu -and $dfu.InstanceId -match 'PWND')
}

function Ensure-FakeCheckra1n {
  param([string]$DistroName)
  $src = Convert-ToWslPath (Join-Path (Get-RepoRoot) 'build\fake-checkra1n.sh')
  & wsl.exe -d $DistroName -u root -- bash -lc @"
set -e
tr -d '\r' < '$src' > /opt/palera1n/fake-checkra1n.sh
chmod 755 /opt/palera1n/fake-checkra1n.sh
test -x /opt/palera1n/fake-checkra1n.sh
"@
  if ($LASTEXITCODE -ne 0) { throw 'Failed to install /opt/palera1n/fake-checkra1n.sh' }
}

function Test-HasOverrideCheckra1n {
  param([string[]]$ArgsIn)
  if ($null -eq $ArgsIn) { $ArgsIn = @() } else { $ArgsIn = @($ArgsIn) }
  for ($j = 0; $j -lt $ArgsIn.Count; $j++) {
    if ($ArgsIn[$j] -eq '-i' -or $ArgsIn[$j] -eq '--override-checkra1n' -or $ArgsIn[$j] -like '-i*') {
      return $true
    }
  }
  return $false
}

function ConvertTo-NativeProcessArgument {
  param([Parameter(Mandatory)][string]$Value)
  if ($Value.Contains('"')) {
    throw "Unsupported quote character in native process argument: $Value"
  }
  if ($Value -match '\s') {
    return '"' + $Value + '"'
  }
  return $Value
}

Write-Section 'palera1n for Windows (WSL2 + usbipd bridge)'

# ---- preflight -----------------------------------------------------------
$usbipd = Get-Usbipd
if (-not $usbipd) {
  Write-Err 'usbipd-win is not installed. Run  .\setup.ps1  first.'
  exit 1
}
$Distro = Resolve-Distro -Preferred $Distro
if (-not $Distro) {
  Write-Err 'No WSL distro found. Run  .\setup.ps1  first.'
  exit 1
}
Write-Info "WSL distro : $Distro"

# runtime present?
$hasBin = (& wsl.exe -d $Distro -u root -- bash -lc "test -x $script:WslBinPath && echo yes" 2>$null)
if ($hasBin -notmatch 'yes') {
  Write-Err "palera1n runtime not found in '$Distro'. Run  .\setup.ps1  first."
  exit 1
}

# ---- list mode -----------------------------------------------------------
$apple = @(Get-AppleUsbDevices)
if ($DoList) {
  Write-Section 'Detected Apple USB devices'
  Format-AppleDevices $apple
  Write-Host ''
  Write-Info 'BUSID is the physical port; it stays constant while checkm8 re-enumerates the device.'
  exit 0
}

# ---- no-attach mode (advanced/manual USB handling) -----------------------
if ($NoAttach) {
  Write-Warn 'USB auto-attach disabled (--no-attach). palera1n will only see devices you attach yourself.'
  & wsl.exe -d $Distro -u root -- $script:WslBinPath @PalArgs
  exit $LASTEXITCODE
}

# ---- pick the device -----------------------------------------------------
if ($apple.Count -eq 0) {
  Write-Err 'No Apple USB device detected. Plug your device in (USB-A cable recommended) and retry.'
  Write-Info 'Tip: run  .\palera1n.ps1 --list  to see what usbipd sees.'
  exit 1
}
$dev = $null
if ($ForceBusId) {
  $dev = $apple | Where-Object { $_.BusId -eq $ForceBusId } | Select-Object -First 1
  if (-not $dev) { Write-Err "No Apple device at BUSID $ForceBusId."; Format-AppleDevices $apple; exit 1 }
} elseif ($apple.Count -eq 1) {
  $dev = $apple[0]
} else {
  Write-Warn 'Multiple Apple devices detected; choose one with --busid <id>:'
  Format-AppleDevices $apple
  exit 1
}
Write-Info ("Target     : BUSID {0}  {1}:{2}  ({3})  {4}" -f $dev.BusId,$dev.Vid,$dev.Pid,$dev.Mode,$dev.Desc)

# ---- optional native gaster pwn (before handing USB to WSL) --------------
$alreadyPwned = Test-DevicePwnedDfu
if ($NativePwn) {
  if ($alreadyPwned) {
    Write-Ok 'Device already reports PWND in DFU - skipping gaster.'
  } else {
    Write-Section 'Native checkm8 (gaster) before WSL handoff'
    # Bridge must not own the device during host-side pwn.
    $usbipdBin = Get-Usbipd
    if ($usbipdBin) {
      & $usbipdBin detach --busid $dev.BusId 2>$null | Out-Null
    }
    $pwnScript = Join-Path $PSScriptRoot 'pwn-native.ps1'
    & $pwnScript
    if ($LASTEXITCODE -ne 0) {
      Write-Err 'Native pwn failed. Fix libusbK / DFU and retry, or use palen1x.'
      exit $LASTEXITCODE
    }
    $alreadyPwned = Test-DevicePwnedDfu
  }
}

# Auto-use fake-checkra1n when device is pwned (or --native-pwn requested).
# Real checkra1n over usbipd re-runs the race and breaks the session.
if (-not $SkipFakeC1 -and ($alreadyPwned -or $NativePwn -or (Test-DevicePwnedDfu))) {
  Ensure-FakeCheckra1n -DistroName $Distro
  if (-not (Test-HasOverrideCheckra1n -ArgsIn $PalArgs)) {
    Write-Info 'Injecting -i /opt/palera1n/fake-checkra1n.sh (skip checkm8 race; upload Pongo only)'
    $PalArgs = @('-i', '/opt/palera1n/fake-checkra1n.sh') + $PalArgs
  }
}

# ---- confirm (we will take the device away from Windows) -----------------
if (-not $AssumeYes) {
  Write-Host ''
  Write-Warn "This hands the device at BUSID $($dev.BusId) to WSL; Windows/iTunes will lose it until you unplug/replug or this finishes."
  $ans = Read-Host 'Continue? [y/N]'
  if ($ans -notmatch '^[Yy]') { Write-Info 'Aborted.'; exit 0 }
}

# ---- boot the WSL VM + load vhci ----------------------------------------
Write-Info 'Booting WSL and loading USB/IP virtual host controller...'
& wsl.exe -d $Distro -u root -- bash -lc 'modprobe vhci-hcd 2>/dev/null; true' | Out-Null

# ---- start the elevated USB/IP bridge watchdog --------------------------
# One UAC prompt; the watchdog then keeps the device bound + attached to WSL
# across every checkm8 re-enumeration (Normal -> Recovery -> DFU -> PongoOS),
# which a plain `usbipd attach --auto-attach` cannot do because Apple changes
# its USB identity per mode.
$tag       = ($dev.BusId -replace '[^0-9A-Za-z]','_')
$stopFile  = Join-Path $env:TEMP ("pln-bridge-stop-{0}.flag" -f $tag)
$bridgeLog = Join-Path $env:TEMP ("pln-bridge-{0}.log" -f $tag)
Remove-Item $stopFile,$bridgeLog -ErrorAction SilentlyContinue

$bridgeScript = Join-Path $PSScriptRoot 'usb-bridge.ps1'
$bridgeArgs = @(
  '-NoProfile','-ExecutionPolicy','Bypass','-File',$bridgeScript,
  '-BusId',$dev.BusId,'-Distro',$Distro,'-StopFile',$stopFile,'-LogFile',$bridgeLog
)
if ($KeepShared) { $bridgeArgs += '-KeepShared' }
$bridgeArgumentLine = (@($bridgeArgs | ForEach-Object {
  ConvertTo-NativeProcessArgument -Value ([string]$_)
}) -join ' ')

Write-Info 'Starting elevated USB/IP bridge (accept the UAC prompt)...'
if (Test-Admin) {
  $bridge = Start-Process -FilePath 'powershell.exe' -ArgumentList $bridgeArgumentLine -PassThru -WindowStyle Hidden
} else {
  $bridge = Start-Process -FilePath 'powershell.exe' -ArgumentList $bridgeArgumentLine -Verb RunAs -PassThru -WindowStyle Hidden
}

$palExit = 1
try {
  # PongoOS is intentionally short-lived until palera1n claims it. Starting a
  # 750ms lsusb preflight before the real consumer can miss the entire attached
  # window (confirmed at runtime: Pongo was attached for ~450ms, then its
  # watchdog rebooted to normal iOS). When Pongo is already the target, launch
  # palera1n immediately and let it wait while the bridge attaches in parallel.
  # Stable Normal/Recovery/DFU devices retain the friendly visibility preflight.
  $isPongoTarget = ([string]$dev.Pid -ieq '4141')
  if ($isPongoTarget) {
    Write-Info 'PongoOS target detected — starting palera1n immediately while the USB/IP bridge attaches.'
  } else {
    # First-time sharing of a NORMAL-mode iPhone usually needs one unplug/replug:
    # Windows' Apple Mobile Device Service holds the device, and usbipd's forced
    # driver swap only takes effect when the device re-enumerates.
    Write-Info 'Waiting for the device to appear inside WSL...'
    $seen = $false
    $replugShown = $false
    for ($t = 0; $t -lt 40; $t++) {
      Start-Sleep -Milliseconds 750
      $ls = (& wsl.exe -d $Distro -u root -- bash -lc "lsusb 2>/dev/null | grep -i '05ac:' || true")
      if ($ls) { $seen = $true; break }
      if ($bridge -and $bridge.HasExited) {
        Write-Err 'The USB bridge exited unexpectedly. Last log lines:'
        if (Test-Path $bridgeLog) { Get-Content $bridgeLog | Select-Object -Last 8 | ForEach-Object { Write-Host "      $_" -ForegroundColor DarkYellow } }
        break
      }
      if (-not $replugShown -and $t -ge 7) {
        Write-Host ''
        Write-Warn '================================================================'
        Write-Warn ' Windows is still holding the device. Do this ONE thing:'
        Write-Warn '   ---> UNPLUG the cable and PLUG IT BACK IN now. <---'
        Write-Warn ' WSL grabs it automatically on reconnect (watchdog is running).'
        Write-Warn '================================================================'
        Write-Host ''
        $replugShown = $true
      }
    }
    if ($seen) {
      Write-Ok 'Device is now visible inside WSL:'
      (& wsl.exe -d $Distro -u root -- bash -lc "lsusb | grep -i '05ac:'") | ForEach-Object { Write-Host "      $_" -ForegroundColor DarkGreen }
    } else {
      Write-Warn 'Device still not visible in WSL. palera1n will keep waiting; the bridge keeps retrying as the device re-enumerates (try another unplug/replug, ideally a USB-A port).'
    }
  }

  Write-Section 'Handing off to palera1n (interactive)'
  Write-Info 'Follow palera1n''s on-screen instructions (DFU steps etc.). Press Ctrl+C to abort.'
  Write-Host ''

  if ($GuiDfuPrompt) {
    # Hold palera1n's getchar() on a FIFO until the GUI writes the signal file
    # AFTER showing the dialog for the exact "Press Enter when ready for DFU mode" line.
    #
    # IMPORTANT: do NOT pass a multi-line script with $FIFO / $(...) via
    # `wsl bash -lc $script` — WSL's non-exec launch path expands those away
    # (mkfifo: missing operand). Write a real script and run with --exec.
    #
    # The GUI sets PALERA1NWIN_RUNTIME to its portable runtime dir (next to the
    # exe). Fall back to %LOCALAPPDATA%\Palera1nWin\runtime for standalone CLI use.
    $runtimeDir = $env:PALERA1NWIN_RUNTIME
    if (-not $runtimeDir) { $runtimeDir = Join-Path $env:LOCALAPPDATA 'Palera1nWin\runtime' }
    $signalWin = Join-Path $runtimeDir 'dfu-enter.signal'
    $signalDir = Split-Path -Parent $signalWin
    if (-not (Test-Path $signalDir)) { New-Item -ItemType Directory -Path $signalDir -Force | Out-Null }
    Remove-Item $signalWin -ErrorAction SilentlyContinue
    $signalWsl = Convert-ToWslPath $signalWin
    $signalEsc = $signalWsl -replace "'", "'\''"

    $quoted = @($PalArgs | ForEach-Object {
      if ($_ -match "[\s'""`$\\]") { "'" + ($_ -replace "'", "'\''") + "'" } else { $_ }
    }) -join ' '

    Write-Info "GUI DFU prompt mode: waiting for dialog OK signal at $signalWin"

    $wrapperWin = Join-Path $env:TEMP ('pln-gui-dfu-{0}.sh' -f [guid]::NewGuid().ToString('N'))
    $bash = @'
set -e
SIGNAL='__SIGNAL__'
FIFO=$(mktemp -u /tmp/pln-dfu-XXXXXX)
mkfifo "$FIFO"
# Keep FIFO open so writers/readers do not get EOF early
exec 3<>"$FIFO"
# v9 fix: run palera1n in the FOREGROUND (not background) so its stdout/stderr
# go straight through the wsl.exe pipe to the GUI. The old approach ran
# palera1n in the background and the signal monitor in the foreground,
# which caused wsl.exe to buffer the background process's output for up to
# 23 seconds — eating the entire 30s orchestrator timeout before any
# pln-run.sh / palera1n output appeared in the log. The signal monitor
# produces no output, so it's safe to background.
(
  while true; do
    if [ -f "$SIGNAL" ]; then
      printf '\n' >&3
      rm -f "$SIGNAL"
      break
    fi
    sleep 0.15
  done
) &
MONPID=$!
set +e
__PALBIN__ __PALARGS__ <"$FIFO"
EXIT=$?
kill $MONPID 2>/dev/null
wait $MONPID 2>/dev/null
exec 3>&-
rm -f "$FIFO"
exit $EXIT
'@
    $bash = $bash.Replace('__SIGNAL__', $signalEsc).
      Replace('__PALBIN__', [string]$script:WslBinPath).
      Replace('__PALARGS__', $quoted)
    # UTF-8 without BOM so bash does not see a garbage first token
    [System.IO.File]::WriteAllText($wrapperWin, ($bash -replace "`r`n", "`n" -replace "`r", "`n"),
      (New-Object System.Text.UTF8Encoding $false))
    $wrapperWsl = Convert-ToWslPath $wrapperWin
    try {
      & wsl.exe -d $Distro -u root --exec bash -- "$wrapperWsl"
    } finally {
      Remove-Item $wrapperWin -ErrorAction SilentlyContinue
    }
  } else {
    & wsl.exe -d $Distro -u root -- $script:WslBinPath @PalArgs
  }
  $palExit = $LASTEXITCODE
  Write-Host ''
  if ($palExit -eq 0) { Write-Ok "palera1n exited cleanly." }
  else { Write-Warn "palera1n exited with code $palExit." }
}
finally {
  # ---- cleanup: signal the bridge to detach/unbind and exit ----
  Write-Info 'Stopping USB bridge...'
  New-Item -ItemType File -Path $stopFile -Force | Out-Null
  if ($bridge) {
    $waited = 0
    while (-not $bridge.HasExited -and $waited -lt 8000) { Start-Sleep -Milliseconds 250; $waited += 250 }
    if (-not $bridge.HasExited) { try { Stop-Process -Id $bridge.Id -Force -ErrorAction SilentlyContinue } catch {} }
  }
  Remove-Item $stopFile -ErrorAction SilentlyContinue
  Write-Ok 'Done. If Windows does not see the device, unplug and replug it.'
}

exit $palExit
