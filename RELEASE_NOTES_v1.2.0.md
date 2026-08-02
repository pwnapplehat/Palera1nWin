# Palera1nWin 1.2.0

## Summary
Hardened Windows openra1n path that completed a full jailbreak on A11 (T8015), plus a faster Pongo→WSL handoff.

## Highlights
- **Vendored/hardened `openra1n`**: case-insensitive YOLO, `CPID:8015` when SRTG is absent, libusb diagnostics, `--upload-only`, unbuffered logs, PongoOS **2.6.3**
- **Two-phase checkm8**: exploit until YOLO → stop → **libusbK** on YOLO → `--upload-only` (WinUSB YOLO fails `libusb_open` with Input/Output Error)
- **Watchdog paused** during openra1n (no mid-YOLO ACCESS_VIOLATION)
- **Skip host libusbK on Pongo `05AC:4141`**: usbipd/WSL owns the payload handoff (removes ~30–60s VBoxUSB↔libusbK fight after Pongo boots)
- Watchdog no longer forces libusbK onto PID 4141
- Faster YOLO→phase-2 handoff when libusb reports IO errors on WinUSB
- Existing: palera1n **v3** tar.gz + CLI remap, dynamic `compatibility/pongo-eras.txt`

## Artifact
- `Palera1nWin-win-x64.zip`
- SHA256: `4B5E8A9F9A2850A7F3CDA5000A418EB95586F7CB09ACD9CC6BAA7AD2B7D47F76`
