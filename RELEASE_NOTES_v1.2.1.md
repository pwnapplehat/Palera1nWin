# Palera1nWin 1.2.1

## Summary
Root-cause fix for checkm8 on Windows: Stage 0 no longer soft-resets back to clean DFU. Verified full jailbreak on A11 (T8015) — YOLO → Pongo → `bootx`.

## Highlights
- **openra1n checkm8**: never claim interface 0 during exploit (match stock). Claiming + `libusb_reset_device` was soft-resetting Windows DFU to clean iBoot (`yolo=no`) instead of YOLO
- Claim only for Pongo `--upload-only` reopen; release interface on close
- After trigger: wait for YOLO re-enumeration; settle before retry if clean DFU returns
- Patch/build scripts persisted under `vendor/openra1n-win/`
- Unchanged from 1.2.0: two-phase YOLO→libusbK→upload, watchdog pause, skip host libusbK on Pongo `4141`, PongoOS **2.6.3**

## Verification
Session `session-20260802-180152.log`: `claim=no` → Trigger sent → YoloDfu/WINUSB → libusbK → upload `yolo=yes` → `05AC:4141` → palera1n `bootx` → Jailbreak flow completed.

## Artifact
- `Palera1nWin-win-x64.zip`
- SHA256: `53E3E1882AD49DDE6005C7DF2767D241EFD1BFFED69B7321C13BEE6F1BE4FE7D`
- Bundled `openra1n.exe` SHA256: `0DFC1A76BB0CE30C6939CCD9D0F1D4C55C4ECB244DD3EDC7AB84B588A376AB0C`
