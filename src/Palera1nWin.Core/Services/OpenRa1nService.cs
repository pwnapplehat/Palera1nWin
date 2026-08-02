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
/// under a live openra1n process causes ACCESS_VIOLATION. After YOLO, libusb
/// often cannot <c>libusb_open</c> WinUSB (Input/Output Error) — upload needs
/// libusbK (verified with the Palera1nWin-hardened binary).
///
/// Reliable dance:
///   1) openra1n from clean DFU until YOLO is stable
///   2) stop openra1n → install libusbK on YOLO → <c>--upload-only</c> (Pongo)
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
        // WinUSB after checkm8 cannot be opened by libusb (IO error) — hand off promptly.
        _yoloStableGrace = yoloStableGrace ?? TimeSpan.FromSeconds(5);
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

        // Already YOLO: skip phase 1 — ensure libusbK, then upload-only.
        if (pre is not null && pre.Mode == DeviceMode.YoloDfu)
        {
            Emit(
                "openra1n",
                "Device already in YOLO DFU — using upload-only path (skip checkm8, boot Pongo).");

            if (!await EnsureYoloLibusbKForUploadAsync(toolchainRoot, overallCts.Token).ConfigureAwait(false))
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
            "Two-phase openra1n: (1) checkm8 until YOLO, (2) rebind libusbK, then Pongo --upload-only.");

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
        // After releasing USB post-trigger, Windows may still be finishing YOLO enum.
        if (afterPhase1 is null || afterPhase1.Mode is not (DeviceMode.YoloDfu or DeviceMode.PwnedDfu))
        {
            Emit("openra1n", "Waiting up to 30s for YOLO DFU after phase-1 handoff...");
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
            while (DateTimeOffset.UtcNow < deadline && !overallCts.IsCancellationRequested)
            {
                await Task.Delay(500, overallCts.Token).ConfigureAwait(false);
                _monitor.PollNow();
                afterPhase1 = FindDfuDevice();
                if (afterPhase1 is not null &&
                    afterPhase1.Mode is DeviceMode.YoloDfu or DeviceMode.PwnedDfu)
                {
                    Emit("openra1n", $"YOLO/Pwned DFU appeared after handoff ({afterPhase1.Mode}).");
                    break;
                }
            }
        }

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
            "Stopping openra1n and installing libusbK before Pongo upload " +
            "(WinUSB YOLO often fails libusb_open with Input/Output Error)...");

        // Ensure process is gone before touching drivers.
        await WaitForOpenRa1nExitAsync(TimeSpan.FromSeconds(5), overallCts.Token).ConfigureAwait(false);

        if (!await EnsureYoloLibusbKForUploadAsync(toolchainRoot, overallCts.Token).ConfigureAwait(false))
        {
            return false;
        }

        // Brief settle so libusb re-sees the rebound device.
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
        var sawLibusbIoError = false;
        var sawTriggerSent = false;
        DateTimeOffset? postTriggerSerialFailSince = null;

        var runTask = ProcessRunner.RunAsync(
            executable,
            args,
            workingDirectory: Path.GetDirectoryName(executable),
            cancellationToken: linkedCts.Token,
            onStdoutLine: line =>
            {
                lastOutputTime = DateTimeOffset.UtcNow;
                Emit("openra1n", $"[{phaseLabel}] {line}");
                if (line.Contains("Input/Output Error", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("LIBUSB_ERROR_IO", StringComparison.OrdinalIgnoreCase))
                {
                    sawLibusbIoError = true;
                }

                if (line.Contains("Trigger sent", StringComparison.OrdinalIgnoreCase))
                {
                    sawTriggerSent = true;
                }

                if (sawTriggerSent &&
                    line.Contains("Failed to read DFU USB serial", StringComparison.OrdinalIgnoreCase))
                {
                    postTriggerSerialFailSince ??= DateTimeOffset.UtcNow;
                }

                if (LooksLikePongoUploadFinished(line))
                {
                    uploadFinished = true;
                }
            },
            onStderrLine: line =>
            {
                lastOutputTime = DateTimeOffset.UtcNow;
                Emit("openra1n", $"[{phaseLabel}] {line}", isError: true);
                if (line.Contains("Input/Output Error", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("LIBUSB_ERROR_IO", StringComparison.OrdinalIgnoreCase))
                {
                    sawLibusbIoError = true;
                }

                if (line.Contains("Trigger sent", StringComparison.OrdinalIgnoreCase))
                {
                    sawTriggerSent = true;
                }

                if (sawTriggerSent &&
                    line.Contains("Failed to read DFU USB serial", StringComparison.OrdinalIgnoreCase))
                {
                    postTriggerSerialFailSince ??= DateTimeOffset.UtcNow;
                }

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
                    // After checkm8, YOLO on WinUSB often cannot be reopened (IO error).
                    // Hand off as soon as we see that — no need to wait the full grace.
                    var grace = sawLibusbIoError && DriverInstaller.IsWinUsbService(svc)
                        ? TimeSpan.FromSeconds(2)
                        : _yoloStableGrace;
                    if (DateTimeOffset.UtcNow - yoloStableSince >= grace)
                    {
                        Emit(
                            "openra1n",
                            $"[{phaseLabel}] YOLO DFU stable on {svc ?? "host-driver"} for " +
                            $"{(int)grace.TotalSeconds}s" +
                            (sawLibusbIoError ? " (libusb IO error — expected on WinUSB)" : string.Empty) +
                            " — stopping for upload-only phase.");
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

            // Do NOT kill openra1n on post-trigger serial-read failures.
            // openra1n parks without reopening after Trigger (TRIGGER_HANDOFF);
            // killing at 3s aborted before YOLO PnP or clean-DFU retry (session-193020).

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
    /// Upload-only phase requires libusbK. YOLO on WinUSB commonly fails
    /// <c>libusb_open</c> with Input/Output Error; the hardened openra1n smoke
    /// test succeeded on YOLO+libusbK.
    /// </summary>
    private async Task<bool> EnsureYoloLibusbKForUploadAsync(string toolchainRoot, CancellationToken cancellationToken)
    {
        _monitor.PollNow();
        var device = FindDfuDevice();
        if (device is null)
        {
            Emit("openra1n", "YOLO/DFU device disappeared before libusbK install.", isError: true);
            return false;
        }

        var service = DriverInstaller.ResolveServiceName(device.DeviceId)
                      ?? DriverInstaller.DetectService(device)
                      ?? device.Service;

        if (DriverInstaller.IsLibusbKService(service))
        {
            Emit("openra1n", $"YOLO/DFU already on libusbK (mode={device.Mode}).");
            return true;
        }

        Emit(
            "openra1n",
            $"Installing libusbK on YOLO/DFU for Pongo upload (was {service ?? "none"}, mode={device.Mode})...");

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
                if (DriverInstaller.IsLibusbKService(after))
                {
                    Emit("openra1n", "libusbK ready on YOLO/DFU via wdi-simple.");
                    return true;
                }
            }

            Emit("openra1n", "Failed to install libusbK on YOLO/DFU.", isError: true);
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
            DriverInstaller.IsLibusbKService(finalSvc))
        {
            Emit("openra1n", $"libusbK ready on YOLO/DFU for Pongo upload ({finalSvc ?? "ok"}).");
            return true;
        }

        Emit(
            "openra1n",
            "Could not install libusbK on YOLO DFU. In Zadig: Apple DFU (YOLO) → libusbK → Replace Driver, then retry.",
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
