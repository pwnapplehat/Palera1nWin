# Palera1nWin-hardened openra1n (Windows)

Source-of-truth copies of the scripts that produce the bundled
`toolchain\dist\openra1n-win\openra1n.exe`.

## What this fork fixes (verified 2026-08-02, A11 T8015)

Relative to stock [mineek/openra1n](https://github.com/mineek/openra1n):

- Case-insensitive `YOLO:` detection
- `CPID:8015` fallback when USB serial lacks `SRTG:[iBoot-…]` (common on YOLO)
- Tolerant `set_configuration` + libusb diagnostics (no silent forever-wait)
- `--upload-only` / `-u` for the two-phase GUI path
- Unbuffered stdout/stderr for GUI log capture
- **Do not claim interface 0 during checkm8** (stock never did; claiming +
  `libusb_reset_device` on Windows soft-resets DFU back to clean iBoot)
- Claim only for the Pongo upload reopen; release on close
- **`TRIGGER_HANDOFF`**: after checkm8 trigger, park without reopening DFU —
  host PnP owns YOLO→WinUSB (reopening blocked enum / aborted handoff)
- 500ms serial-descriptor timeout + backoff on rejected opens
- Embedded PongoOS **2.6.3** (from palera1n resources)

## Rebuild (WSL + MinGW)

Working tree for the full mineek clone + payloads lives beside this repo at
`E:\Work\Palera1n-Windows` (or set `ROOT` / `OPENRA1N_SRC` / `USB_ROOT`).

```bash
# From WSL:
bash /mnt/e/Work/Palera1n-Windows/build/build-openra1n-win.sh
# Output: E:\Work\Palera1n-Windows\dist\openra1n-win\openra1n.exe (+ libusbK.dll)
```

`build-openra1n-win.sh` resets vendored `openra1n.c` from git, applies
`patch-openra1n-win-hardened.py`, embeds palera1n’s `Pongo.bin`, and links
MinGW static libusb.

Keep these scripts in sync with `E:\Work\Palera1n-Windows\build\` when editing.
