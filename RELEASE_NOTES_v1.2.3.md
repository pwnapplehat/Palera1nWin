# Palera1nWin 1.2.3

## Summary
Root-cause fix for post-checkm8 YOLO handoff on Windows. After Trigger, openra1n no longer reopens DFU — it parks and lets host PnP finish YOLO→WinUSB. Verified full jailbreak on A11 (T8015).

## Highlights
- **`TRIGGER_HANDOFF`**: after Stage 0, park up to 60s without reopening DFU (matches the proven success path where YOLO lands on WinUSB while openra1n leaves the bus alone)
- Removed aggressive GUI kill on unreadable post-trigger serial (that aborted before YOLO/retry)
- Serial-descriptor reads use a 500ms timeout; rejected opens back off 250ms (no 30Hz hammer)
- Still: no interface claim during checkm8; claim only for Pongo `--upload-only`; two-phase YOLO→libusbK→upload; skip host libusbK on Pongo `4141`; PongoOS **2.6.3**

## Verification
Session `session-20260802-194037.log`: Trigger → park → `YoloDfu`/WINUSB → libusbK → upload `yolo=yes` → `05AC:4141` → palera1n `bootx` → Jailbreak flow completed.

## Artifact
- `Palera1nWin-win-x64.zip`
- SHA256: `573130C50C0D97AB2123A8702163F80A0CA39AE0B33BFFC91D8614E2696148EC`
- Bundled `openra1n.exe` SHA256: `CC772529256599F4EB60DA52F73463EA463BC0E20E3B93002B75F4B579927A73`
