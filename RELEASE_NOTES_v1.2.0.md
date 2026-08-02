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

## Test plan
- [x] 76 Core unit tests
- [x] Live: phase1→YOLO→libusbK→Pongo→palera1n `bootx` (session-20260802-173756)
- [ ] Retest once with 1.2.0: confirm Pongo→payload gap is much shorter (no wdi on 4141)
