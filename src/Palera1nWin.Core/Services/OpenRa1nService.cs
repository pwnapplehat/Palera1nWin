using Palera1nWin.Core.Drivers;
using Palera1nWin.Core.Models;
using Palera1nWin.Core.Settings;
using Palera1nWin.Core.Usb;
using Palera1nWin.Core.Util;

namespace Palera1nWin.Core.Services;

/// <summary>
/// Runs Windows <c>openra1n.exe</c> until PongoOS (05AC:4141) appears.
///
/// checkm8 on Windows usually re-enums YOLO DFU onto WinUSB. Rebinding drivers
/// under a live openra1n process causes ACCESS_VIOLATION. Forcing libusbK for
/// the upload-only phase can also leave stock libusb unable to open the device.
///
/// Reliable dance with the Palera1nWin-hardened openra1n:
///   1) openra1n from clean DFU until YOLO is stable on a host driver (WinUSB or libusbK)
///   2) stop openra1n → keep that driver (do not force a rebind) → start upload-only
///      (<c>--upload-only</c>; case-insensitive YOLO skips exploit and boots Pongo)
/// </summary>
public sealed class OpenRa1nService : IDisposable
{
    private readonly AppleUsbMonitor _monitor;
    private readonly bool _ownsMonitor;
    private readonly AppSettings? _settings;
    private readonly TimeSpan _pongoTimeout;
    private readonly TimeSpan _postUploadGrace;
    private readonly TimeSpan _stuckTimeout;
    private readonly TimeSpan _yoloStableGrace;

    public OpenRa1nService(
        AppleUsbMonitor? monitor = null,
        AppSettings? settings = null,
        TimeSpan? pongoTimeout = null,
        TimeSpan? postUploadGrace = null,
        TimeSpan? stuckTimeout = null,
        TimeSpan? yoloStableGrace = null)
    {
        if (monitor is null)
        {
            _monitor = new AppleUsbMonitor();
            _ownsMonitor = true;
        }
        else
        {
            _monitor = monitor;
            _ownsMonitor = false;
        }

        _settings = settings;
        _pongoTimeout = pongoTimeout ?? TimeSpan.FromMinutes(10);
        _postUploadGrace = postUploadGrace ?? TimeSpan.FromSeconds(90);
        _stuckTimeout = stuckTimeout ?? TimeSpan.FromSeconds(60);
        // How long YOLO must sit on a host-usable driver before we stop for upload-only.
        _yoloStableGrace = yoloStableGrace ?? TimeSpan.FromSeconds(8);
    }

    public event EventHandler<LogLine>? LogReceived;

    public async Task<bool> RunUntilPongoAsync(
        string toolchainRoot,
        CancellationToken cancellationToken = default)
    {
        var executable = Paths.GetOpenRa1nExecutable(toolchainRoot);
        if (!File.Exists(executable))
        {
            Emit("openra1n", $"Missing executable: {executable}", isError: true);
            return false;
        }

        using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        overallCts.CancelAfter(_pongoTimeout);

        _monitor.PollNow();
        var pre = FindDfuDevice();

        // Already YOLO: skip phase 1 — keep host driver, then upload-only run.
        if (pre is not null && pre.Mode == DeviceMode.YoloDfu)
        {
            Emit(
                "openra1n",
                "Device already in YOLO DFU — using upload-only path (skip checkm8, boot Pongo).");

            if (!await EnsureYoloHostDriverAsync(toolchainRoot, overallCts.Token).ConfigureAwait(false))
            {
                return false;
            }

            return await RunOpenRa1nAttemptAsync(
                    executable,
                    toolchainRoot,
                    phaseLabel: "phase-2/upload",
                    allowStartOnYolo: true,
                    stopOnYoloStable: false,
                    uploadOnly: true,
                    overallCts.Token)
                .ConfigureAwait(false);
        }

        Emit(
            "openra1n",
            "Two-phase openra1n: (1) checkm8 until YOLO, (2) keep WinUSB/libusbK, then Pongo upload-only.");

        // Phase 1 — exploit until YOLO is stable on a host driver, or Pongo already.
        var phase1 = await RunOpenRa1nAttemptAsync(
                executable,
                toolchainRoot,
                phaseLabel: "phase-1/checkm8",
                allowStartOnYolo: false,
                stopOnYoloStable: true,
                uploadOnly: false,
                overallCts.Token)
            .ConfigureAwait(false);

        if (phase1)
        {
            return true;
        }

        if (overallCts.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        _monitor.PollNow();
        var afterPhase1 = FindDfuDevice();
        if (afterPhase1 is null || afterPhase1.Mode is not (DeviceMode.YoloDfu or DeviceMode.PwnedDfu))
        {
            Emit(
                "openra1n",
                "Phase 1 ended without YOLO DFU or Pongo. Force-reboot to clean DFU and retry.",
                isError: true);
            return false;
        }

        Emit(
            "openra1n",
            $"Phase 1 reached {afterPhase1.Mode} (service={afterPhase1.Service ?? "none"}). " +
            "Stopping openra1n; keeping host driver for Pongo upload (no forced libusbK rebind)...");

        // Ensure process is gone before starting phase 2.
        await WaitForOpenRa1nExitAsync(TimeSpan.FromSeconds(5), overallCts.Token).ConfigureAwait(false);

        if (!await EnsureYoloHostDriverAsync(toolchainRoot, overallCts.Token).ConfigureAwait(false))
        {
            return false;
        }

        // Brief settle so libusb re-sees the device after process exit.
        await Task.Delay(2000, overallCts.Token).ConfigureAwait(false);

        return await RunOpenRa1nAttemptAsync(
                executable,
                toolchainRoot,
                phaseLabel: "phase-2/upload",
                allowStartOnYolo: true,
                stopOnYoloStable: false,
                uploadOnly: true,
                overallCts.Token)
            .ConfigureAwait(false);
    }

    private async Task<bool> RunOpenRa1nAttemptAsync(
        string executable,
        string toolchainRoot,
        string phaseLabel,
        bool allowStartOnYolo,
        bool stopOnYoloStable,
        bool uploadOnly,
        CancellationToken cancellationToken)
    {
        _monitor.PollNow();
        var preDevice = FindDfuDevice();
        if (preDevice is not null &&
            preDevice.Mode == DeviceMode.YoloDfu &&
            !allowStartOnYolo)
        {
            Emit(
                "openra1n",
                $"[{phaseLabel}] Refusing to start checkm8 on YOLO without upload-only mode.",
                isError: true);
            return false;
        }

        var args = uploadOnly ? new[] { "--upload-only" } : Array.Empty<string>();
        Emit(
            "openra1n",
            uploadOnly
                ? $"[{phaseLabel}] Starting {executable} --upload-only"
                : $"[{phaseLabel}] Starting {executable}");

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var uploadFinished = false;
        var lastOutputTime = DateTimeOffset.UtcNow;
        var lastStageLog = DateTimeOffset.MinValue;
        DateTimeOffset? yoloStableSince = null;
        var stoppedForPhase2 = false;

        var runTask = ProcessRunner.RunAsync(
            executable,
            args,
            workingDirectory: Path.GetDirectoryName(executable),
            cancellationToken: linkedCts.Token,
            onStdoutLine: line =>
            {
                lastOutputTime = DateTimeOffset.UtcNow;
                Emit("openra1n", $"[{phaseLabel}] {line}");
                if (LooksLikePongoUploadFinished(line))
                {
                    uploadFinished = true;
                }
            },
            onStderrLine: line =>
            {
                lastOutputTime = DateTimeOffset.UtcNow;
                Emit("openra1n", $"[{phaseLabel}] {line}", isError: true);
                if (LooksLikePongoUploadFinished(line))
                {
                    uploadFinished = true;
                }
            });

        while (!linkedCts.Token.IsCancellationRequested)
        {
            if (await TryDetectPongoAsync(linkedCts.Token).ConfigureAwait(false))
            {
                // Let process exit naturally if possible; don't leave orphans.
                try { linkedCts.Cancel(); } catch { /* ignore */ }
                try { await runTask.ConfigureAwait(false); } catch { /* ignore */ }
                return true;
            }

            var device = _monitor.ScanDevices()
                .FirstOrDefault(d => d.IsPresent && d.ProductId is 0x1227 or 0x4141);

            if (device is not null &&
                device.Mode is DeviceMode.PwnedDfu or DeviceMode.YoloDfu &&
                (DateTimeOffset.UtcNow - lastStageLog).TotalSeconds >= 5)
            {
                lastStageLog = DateTimeOffset.UtcNow;
                var svc = DriverInstaller.ResolveServiceName(device.DeviceId)
                          ?? DriverInstaller.DetectService(device)
                          ?? device.Service;
                Emit("openra1n", $"[{phaseLabel}] checkm8 stage: {device.Mode} service={svc ?? "(none)"}");
            }

            if (stopOnYoloStable && device is not null && device.Mode == DeviceMode.YoloDfu)
            {
                var svc = DriverInstaller.ResolveServiceName(device.DeviceId)
                          ?? DriverInstaller.DetectService(device)
                          ?? device.Service;

                if (DriverInstaller.IsUsbipdStubService(svc))
                {
                    yoloStableSince = null;
                }
                else if (IsHostUsableAppleDriver(svc))
                {
                    yoloStableSince ??= DateTimeOffset.UtcNow;
                    if (DateTimeOffset.UtcNow - yoloStableSince >= _yoloStableGrace)
                    {
                        Emit(
                            "openra1n",
                            $"[{phaseLabel}] YOLO DFU stable on {svc ?? "host-driver"} for " +
                            $"{(int)_yoloStableGrace.TotalSeconds}s — stopping for upload-only phase.");
                        stoppedForPhase2 = true;
                        linkedCts.Cancel();
                        break;
                    }
                }
                else
                {
                    yoloStableSince = null;
                }
            }

            // Stuck: no stdout. Phase 1 with YOLO → hand off to upload-only.
            // Phase 2 with YOLO on WinUSB/libusbK → keep waiting (overall timeout bounds us).
            if (!runTask.IsCompleted &&
                DateTimeOffset.UtcNow - lastOutputTime > _stuckTimeout)
            {
                _monitor.PollNow();
                var stuckDevice = FindDfuDevice();
                if (stopOnYoloStable &&
                    stuckDevice is not null &&
                    stuckDevice.Mode is DeviceMode.YoloDfu or DeviceMode.PwnedDfu)
                {
                    Emit(
                        "openra1n",
                        $"[{phaseLabel}] No openra1n output for {(int)_stuckTimeout.TotalSeconds}s " +
                        $"but device is {stuckDevice.Mode} — stopping for upload-only phase.",
                        isError: true);
                    stoppedForPhase2 = true;
                    linkedCts.Cancel();
                    break;
                }

                if (allowStartOnYolo &&
                    stuckDevice is not null &&
                    stuckDevice.Mode is DeviceMode.YoloDfu or DeviceMode.PwnedDfu)
                {
                    var stuckSvc = DriverInstaller.ResolveServiceName(stuckDevice.DeviceId)
                                   ?? DriverInstaller.DetectService(stuckDevice)
                                   ?? stuckDevice.Service;
                    if (IsHostUsableAppleDriver(stuckSvc))
                    {
                        Emit(
                            "openra1n",
                            $"[{phaseLabel}] No openra1n stdout for {(int)_stuckTimeout.TotalSeconds}s, " +
                            $"but {stuckDevice.Mode}+{stuckSvc ?? "driver"} is present — waiting for Pongo " +
                            "(upload may be silent; overall timeout still applies).");
                        lastOutputTime = DateTimeOffset.UtcNow;
                        continue;
                    }
                }

                Emit(
                    "openra1n",
                    $"[{phaseLabel}] openra1n has produced no output for {(int)_stuckTimeout.TotalSeconds}s — " +
                    "likely hung. Killing. Force-reboot to clean DFU if this was not mid-YOLO.",
                    isError: true);
                linkedCts.Cancel();
                break;
            }

            if (runTask.IsCompleted)
            {
                break;
            }

            try
            {
                await Task.Delay(500, linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        ProcessResult? result = null;
        try
        {
            result = await runTask.ConfigureAwait(false);
            if (result.ExitCode == unchecked((int)0xC0000005) || result.ExitCode == -1073741819)
            {
                Emit(
                    "openra1n",
                    $"[{phaseLabel}] openra1n crashed (ACCESS_VIOLATION). " +
                    "Usually a driver was rebound under a live process, or DFU was on VBoxUSB.",
                    isError: true);
            }
            else if (!stoppedForPhase2)
            {
                Emit("openra1n", $"[{phaseLabel}] openra1n exited with code {result.ExitCode}");
            }
            else
            {
                Emit("openra1n", $"[{phaseLabel}] openra1n stopped for upload-only handoff.");
            }

            if (LooksLikePongoUploadFinished(result.CombinedOutput))
            {
                uploadFinished = true;
            }
        }
        catch (OperationCanceledException)
        {
            Emit(
                "openra1n",
                stoppedForPhase2
                    ? $"[{phaseLabel}] openra1n cancelled for upload-only handoff."
                    : $"[{phaseLabel}] openra1n wait cancelled/timed out.",
                isError: !stoppedForPhase2);
        }

        if (await TryDetectPongoAsync(cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        // Intentional stop for phase-2 handoff — not a failure yet.
        if (stoppedForPhase2)
        {
            return false;
        }

        var shouldGraceWait = uploadFinished || result?.ExitCode == 0;
        if (shouldGraceWait && !cancellationToken.IsCancellationRequested)
        {
            Emit(
                "openra1n",
                $"[{phaseLabel}] Pongo upload done — waiting up to {(int)_postUploadGrace.TotalSeconds}s " +
                "for 05AC:4141...");

            var graceDeadline = DateTimeOffset.UtcNow + _postUploadGrace;
            while (DateTimeOffset.UtcNow < graceDeadline && !cancellationToken.IsCancellationRequested)
            {
                if (await TryDetectPongoAsync(cancellationToken).ConfigureAwait(false))
                {
                    return true;
                }

                try
                {
                    await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        if (!stopOnYoloStable)
        {
            Emit("openra1n", $"[{phaseLabel}] PongoOS USB device (05AC:4141) not seen.", isError: true);
        }

        return false;
    }

    /// <summary>
    /// Ensure YOLO/DFU is on a host driver openra1n can talk to (WinUSB or libusbK).
    /// Prefer leaving the current driver alone — forced libusbK rebind after phase 1
    /// has caused silent open hangs with statically-linked libusb.
    /// Only install libusbK when the device is on stub/Apple/empty.
    /// </summary>
    private async Task<bool> EnsureYoloHostDriverAsync(string toolchainRoot, CancellationToken cancellationToken)
    {
        _monitor.PollNow();
        var device = FindDfuDevice();
        if (device is null)
        {
            Emit("openra1n", "YOLO/DFU device disappeared before host-driver check.", isError: true);
            return false;
        }

        var service = DriverInstaller.ResolveServiceName(device.DeviceId)
                      ?? DriverInstaller.DetectService(device)
                      ?? device.Service;

        if (IsHostUsableAppleDriver(service))
        {
            Emit(
                "openra1n",
                $"YOLO/DFU already on host-usable driver {service} (mode={device.Mode}) — keeping it.");
            return true;
        }

        if (DriverInstaller.IsUsbipdStubService(service))
        {
            Emit(
                "openra1n",
                $"YOLO/DFU is on usbipd stub ({service}) — replacing with libusbK so openra1n can open it...");
        }
        else
        {
            Emit(
                "openra1n",
                $"YOLO/DFU on unusable service {service ?? "none"} — installing libusbK...");
        }

        if (_settings is null)
        {
            var wdi = Paths.GetWdiSimpleExecutable(toolchainRoot);
            if (!File.Exists(wdi))
            {
                Emit("openra1n", "wdi-simple.exe missing — cannot install libusbK.", isError: true);
                return false;
            }

            for (var i = 0; i < 3; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await DriverInstaller.RunWdiSimpleOnceAsync(wdi, 0x1227, cancellationToken)
                    .ConfigureAwait(false);
                await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
                var after = DriverInstaller.ResolveServiceName(FindDfuDevice()?.DeviceId ?? string.Empty)
                            ?? FindDfuDevice()?.Service;
                if (IsHostUsableAppleDriver(after))
                {
                    Emit("openra1n", $"Host driver ready on YOLO/DFU ({after}).");
                    return true;
                }
            }

            Emit("openra1n", "Failed to install a host-usable driver on YOLO/DFU.", isError: true);
            return false;
        }

        var installer = new DriverInstaller(_settings, _monitor);
        var progress = new Progress<ProgressEventArgs>(e => Emit("openra1n", e.Message));
        var result = await installer.EnsureLibusbKAsync(0x1227, progress, cancellationToken)
            .ConfigureAwait(false);

        _monitor.PollNow();
        var finalSvc = DriverInstaller.ResolveServiceName(FindDfuDevice()?.DeviceId ?? string.Empty)
                       ?? FindDfuDevice()?.Service;
        if (result is DriverInstallResult.Installed or DriverInstallResult.AlreadyOk ||
            IsHostUsableAppleDriver(finalSvc))
        {
            Emit("openra1n", $"Host driver ready on YOLO/DFU for Pongo upload ({finalSvc ?? "ok"}).");
            return true;
        }

        Emit(
            "openra1n",
            "Could not get WinUSB/libusbK on YOLO DFU. In Zadig: Apple DFU (YOLO) → WinUSB or libusbK → Replace Driver, then retry.",
            isError: true);
        return false;
    }

    private static bool IsHostUsableAppleDriver(string? service)
        => DriverInstaller.IsWinUsbService(service) || DriverInstaller.IsLibusbKService(service);

    private static async Task WaitForOpenRa1nExitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (System.Diagnostics.Process.GetProcessesByName("openra1n").Length == 0)
                {
                    return;
                }
            }
            catch
            {
                return;
            }

            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            foreach (var p in System.Diagnostics.Process.GetProcessesByName("openra1n"))
            {
                try
                {
                    p.Kill(entireProcessTree: true);
                    p.Dispose();
                }
                catch
                {
                    // best effort
                }
            }
        }
        catch
        {
            // best effort
        }
    }

    private AppleUsbDevice? FindDfuDevice()
    {
        _monitor.PollNow();
        return _monitor.ScanDevices()
            .FirstOrDefault(d => d.IsPresent && d.ProductId == 0x1227);
    }

    private async Task<bool> TryDetectPongoAsync(CancellationToken cancellationToken)
    {
        _monitor.PollNow();
        if (IsPongoPresent())
        {
            Emit("openra1n", "PongoOS USB device detected (05AC:4141).");
            return true;
        }

        await Task.CompletedTask.ConfigureAwait(false);
        return false;
    }

    private bool IsPongoPresent()
    {
        if (_monitor.ScanDevices().Any(d => d.ProductId == 0x4141 && !string.IsNullOrWhiteSpace(d.DeviceId)))
        {
            return true;
        }

        return _monitor.IsPongoVisibleInUsbipd();
    }

    private static bool LooksLikePongoUploadFinished(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return text.Contains("pongoOS sent", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("Pongo upload finished", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("look for 05ac:4141", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("look for 05AC:4141", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("YOLO ready - booting PongoOS", StringComparison.OrdinalIgnoreCase);
    }

    private void Emit(string source, string message, bool isError = false)
    {
        LogReceived?.Invoke(this, new LogLine
        {
            Source = source,
            Message = message,
            IsError = isError,
        });
    }

    public void Dispose()
    {
        if (_ownsMonitor)
        {
            _monitor.Dispose();
        }
    }
}
