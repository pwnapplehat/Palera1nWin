using Palera1nWin.Core.Drivers;
using Palera1nWin.Core.Models;
using Palera1nWin.Core.Settings;
using Palera1nWin.Core.Usb;
using Palera1nWin.Core.Util;

namespace Palera1nWin.Core.Services;

/// <summary>
/// Runs Windows <c>openra1n.exe</c> until PongoOS (05AC:4141) appears.
///
/// Windows checkm8 almost always re-enums into YOLO DFU on WinUSB mid-flight.
/// Rebinding libusbK under a live openra1n process causes ACCESS_VIOLATION;
/// never rebinding leaves openra1n hung on YOLO+WinUSB. The reliable dance
/// (matching manual Zadig guides) is two-phase:
///   1) openra1n from clean DFU until YOLO is stable
///   2) stop openra1n → install libusbK on YOLO → start openra1n again
///      (patched binary skips exploit on YOLO: and uploads Pongo)
/// </summary>
public sealed class OpenRa1nService : IDisposable
{
    private readonly AppleUsbMonitor _monitor;
    private readonly bool _ownsMonitor;
    private readonly AppSettings? _settings;
    private readonly TimeSpan _pongoTimeout;
    private readonly TimeSpan _postUploadGrace;
    private readonly TimeSpan _stuckTimeout;
    private readonly TimeSpan _yoloWinUsbGrace;

    public OpenRa1nService(
        AppleUsbMonitor? monitor = null,
        AppSettings? settings = null,
        TimeSpan? pongoTimeout = null,
        TimeSpan? postUploadGrace = null,
        TimeSpan? stuckTimeout = null,
        TimeSpan? yoloWinUsbGrace = null)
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
        // How long YOLO may sit on a non-libusbK driver before we stop + rebind.
        _yoloWinUsbGrace = yoloWinUsbGrace ?? TimeSpan.FromSeconds(8);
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

        // Already YOLO: skip phase 1 — rebind if needed, then upload-only run.
        if (pre is not null && pre.Mode == DeviceMode.YoloDfu)
        {
            Emit(
                "openra1n",
                "Device already in YOLO DFU — using upload-only path (skip checkm8, boot Pongo).");

            if (!await EnsureYoloLibusbKAsync(toolchainRoot, overallCts.Token).ConfigureAwait(false))
            {
                return false;
            }

            return await RunOpenRa1nAttemptAsync(
                    executable,
                    toolchainRoot,
                    phaseLabel: "phase-2/upload",
                    allowStartOnYolo: true,
                    stopOnYoloWinUsb: false,
                    overallCts.Token)
                .ConfigureAwait(false);
        }

        Emit(
            "openra1n",
            "Two-phase openra1n: (1) checkm8 until YOLO, (2) rebind libusbK, then Pongo upload.");

        // Phase 1 — exploit until YOLO on wrong driver, or Pongo already, or natural exit.
        var phase1 = await RunOpenRa1nAttemptAsync(
                executable,
                toolchainRoot,
                phaseLabel: "phase-1/checkm8",
                allowStartOnYolo: false,
                stopOnYoloWinUsb: true,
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
            "Stopping openra1n and rebinding libusbK before Pongo upload...");

        // Ensure process is gone before touching drivers.
        await WaitForOpenRa1nExitAsync(TimeSpan.FromSeconds(5), overallCts.Token).ConfigureAwait(false);

        if (!await EnsureYoloLibusbKAsync(toolchainRoot, overallCts.Token).ConfigureAwait(false))
        {
            return false;
        }

        // Brief settle so libusb sees the rebound device.
        await Task.Delay(2000, overallCts.Token).ConfigureAwait(false);

        return await RunOpenRa1nAttemptAsync(
                executable,
                toolchainRoot,
                phaseLabel: "phase-2/upload",
                allowStartOnYolo: true,
                stopOnYoloWinUsb: false,
                overallCts.Token)
            .ConfigureAwait(false);
    }

    private async Task<bool> RunOpenRa1nAttemptAsync(
        string executable,
        string toolchainRoot,
        string phaseLabel,
        bool allowStartOnYolo,
        bool stopOnYoloWinUsb,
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

        Emit("openra1n", $"[{phaseLabel}] Starting {executable}");

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var uploadFinished = false;
        var lastOutputTime = DateTimeOffset.UtcNow;
        var lastStageLog = DateTimeOffset.MinValue;
        DateTimeOffset? yoloWrongDriverSince = null;
        var stoppedForRebind = false;

        var runTask = ProcessRunner.RunAsync(
            executable,
            Array.Empty<string>(),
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

            if (stopOnYoloWinUsb && device is not null && device.Mode == DeviceMode.YoloDfu)
            {
                var svc = DriverInstaller.ResolveServiceName(device.DeviceId)
                          ?? DriverInstaller.DetectService(device)
                          ?? device.Service;

                if (!DriverInstaller.IsLibusbKService(svc) &&
                    !DriverInstaller.IsUsbipdStubService(svc))
                {
                    yoloWrongDriverSince ??= DateTimeOffset.UtcNow;
                    if (DateTimeOffset.UtcNow - yoloWrongDriverSince >= _yoloWinUsbGrace)
                    {
                        Emit(
                            "openra1n",
                            $"[{phaseLabel}] YOLO DFU on {svc ?? "non-libusbK"} for " +
                            $"{(int)_yoloWinUsbGrace.TotalSeconds}s — stopping openra1n to rebind libusbK " +
                            "(manual Zadig step, automated).");
                        stoppedForRebind = true;
                        linkedCts.Cancel();
                        break;
                    }
                }
                else
                {
                    yoloWrongDriverSince = null;
                }
            }

            // Stuck: no stdout. On phase 1 with YOLO present, treat as rebind signal.
            // Phase 2 upload is often silent (fully buffered stdout / long USB xfer);
            // if YOLO|PWND is already on libusbK, keep waiting for 05AC:4141 — overall
            // timeout still bounds the attempt.
            if (!runTask.IsCompleted &&
                DateTimeOffset.UtcNow - lastOutputTime > _stuckTimeout)
            {
                _monitor.PollNow();
                var stuckDevice = FindDfuDevice();
                if (stopOnYoloWinUsb &&
                    stuckDevice is not null &&
                    stuckDevice.Mode is DeviceMode.YoloDfu or DeviceMode.PwnedDfu)
                {
                    Emit(
                        "openra1n",
                        $"[{phaseLabel}] No openra1n output for {(int)_stuckTimeout.TotalSeconds}s " +
                        $"but device is {stuckDevice.Mode} — stopping for libusbK rebind / phase 2.",
                        isError: true);
                    stoppedForRebind = true;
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
                    if (DriverInstaller.IsLibusbKService(stuckSvc))
                    {
                        Emit(
                            "openra1n",
                            $"[{phaseLabel}] No openra1n stdout for {(int)_stuckTimeout.TotalSeconds}s, " +
                            $"but {stuckDevice.Mode}+libusbK is present — waiting for Pongo " +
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
            else if (!stoppedForRebind)
            {
                Emit("openra1n", $"[{phaseLabel}] openra1n exited with code {result.ExitCode}");
            }
            else
            {
                Emit("openra1n", $"[{phaseLabel}] openra1n stopped for YOLO libusbK rebind.");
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
                stoppedForRebind
                    ? $"[{phaseLabel}] openra1n cancelled for rebind."
                    : $"[{phaseLabel}] openra1n wait cancelled/timed out.",
                isError: !stoppedForRebind);
        }

        if (await TryDetectPongoAsync(cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        // Intentional stop for phase-2 handoff — not a failure yet.
        if (stoppedForRebind)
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

        if (!stopOnYoloWinUsb)
        {
            Emit("openra1n", $"[{phaseLabel}] PongoOS USB device (05AC:4141) not seen.", isError: true);
        }

        return false;
    }

    private async Task<bool> EnsureYoloLibusbKAsync(string toolchainRoot, CancellationToken cancellationToken)
    {
        _monitor.PollNow();
        var device = FindDfuDevice();
        if (device is null)
        {
            Emit("openra1n", "YOLO/DFU device disappeared before libusbK rebind.", isError: true);
            return false;
        }

        var service = DriverInstaller.ResolveServiceName(device.DeviceId)
                      ?? DriverInstaller.DetectService(device);
        if (DriverInstaller.IsLibusbKService(service))
        {
            Emit("openra1n", $"YOLO/DFU already on libusbK (mode={device.Mode}).");
            return true;
        }

        Emit(
            "openra1n",
            $"Rebinding YOLO/DFU to libusbK (was {service ?? "none"}, mode={device.Mode})...");

        if (_settings is null)
        {
            // Fallback without settings: call wdi-simple directly.
            var wdi = Paths.GetWdiSimpleExecutable(toolchainRoot);
            if (!File.Exists(wdi))
            {
                Emit("openra1n", "wdi-simple.exe missing — cannot rebind libusbK.", isError: true);
                return false;
            }

            for (var i = 0; i < 3; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await DriverInstaller.RunWdiSimpleOnceAsync(wdi, 0x1227, cancellationToken)
                    .ConfigureAwait(false);
                await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
                var after = DriverInstaller.ResolveServiceName(FindDfuDevice()?.DeviceId ?? string.Empty);
                if (DriverInstaller.IsLibusbKService(after))
                {
                    Emit("openra1n", "libusbK rebound on YOLO/DFU via wdi-simple.");
                    return true;
                }
            }

            Emit("openra1n", "Failed to rebind libusbK on YOLO/DFU.", isError: true);
            return false;
        }

        var installer = new DriverInstaller(_settings, _monitor);
        var progress = new Progress<ProgressEventArgs>(e => Emit("openra1n", e.Message));
        var result = await installer.EnsureLibusbKAsync(0x1227, progress, cancellationToken)
            .ConfigureAwait(false);

        if (result is DriverInstallResult.Installed or DriverInstallResult.AlreadyOk)
        {
            Emit("openra1n", "libusbK ready on YOLO/DFU for Pongo upload.");
            return true;
        }

        Emit(
            "openra1n",
            "Could not install libusbK on YOLO DFU. In Zadig: Apple DFU (YOLO) → libusbK → Replace Driver, then retry.",
            isError: true);
        return false;
    }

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
