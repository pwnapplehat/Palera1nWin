# Palera1nWin 1.2.4

## Summary

Adds a production GUI path for removing palera1n when the on-device loader does
not expose Restore System. Revert now uses the same hardened Windows-native
checkm8 → YOLO → PongoOS pipeline as jailbreak, then runs mode-aware
`palera1n --force-revert` in WSL.

## Highlights

- Added **Revert Jailbreak** in the Jailbreak tab with an explicit destructive-action confirmation
- Sends the mode flag required by the real CLI: `-l --force-revert` for rootless and `-f --force-revert` for rootful
- Both modes use the native openra1n/DFU pipeline; stock checkra1n is never allowed to run over WSL/usbipd
- PongoOS PID `4141` skips the 750 ms visibility preflight so palera1n is already waiting while usbipd attaches
- Jailbreak and revert share typed Pongo-loss detection: v2 fallback prompts abort immediately, while v3 waiting is bounded to 45 seconds
- Lost Pongo handoffs abort before stock checkra1n and retry the native Pongo pipeline once, with guaranteed bridge detach/unbind cleanup
- Restored Apple Mobile Device Service shutdown in the normal jailbreak flow after shared-pipeline refactoring
- Destructive confirmation uses explicit button labels, Danger styling, and Cancel as the primary/default choice
- Release inputs are versioned or SHA256-pinned; the bundler rejects machine-local toolchain drift and normalizes the tracked launcher to UTF-8/LF
- USB bridge launch arguments are explicitly quoted for portable release paths containing spaces
- Added verified PongoOS 2.6.3 compatibility metadata for upstream `v3.0.0-beta.2` (published 2026-08-03)

## Live verification

`session-20260813-135755.log` on A11/T8015:

1. Native openra1n Stage 0 succeeded
2. YOLO stabilized on WinUSB and rebound to libusbK
3. PongoOS `05AC:4141` booted
4. The PID `4141` fast path started palera1n immediately
5. palera1n reported `Found PongoOS USB Device`, `Booting Kernel...`, and exited cleanly
6. The orchestrator reported the jailbreak revert completed

## Automated verification

- Release solution build: 0 warnings, 0 errors
- Unit tests: 84 passed, 0 failed
- Bundled PowerShell scripts: all parse cleanly
- Official upstream `v3.0.0-beta.2` Linux asset SHA256 verified as `A8DCA80A20F99ED9DA5355F33E78B191A871C7D463C922ABF52D51F33999AC65`
- Upstream `v3.0.0-beta.2` embedded Pongo signature: `pongoOS-2.6.3-e98323f8`

## Removal behavior

User data is retained. Upstream palera1n notes that some jailbreak files can
remain and deleted jailbreak app icons may stay in the icon cache temporarily;
reboot once if stale icons remain.

## Artifact

- File: `Palera1nWin-win-x64.zip` (83.6 MB)
- SHA256: `A0DCA7402E7317277F743E61F8D80EC46EA837CAD840C8587D826C18F6DC5CD0`
- Bundled `openra1n.exe` SHA256: `CC772529256599F4EB60DA52F73463EA463BC0E20E3B93002B75F4B579927A73`
- Bundled `palera1n.ps1` SHA256: `E7E83B578242651263CC69D89B200772E628EDCE4231DB9DFD446AF26025E6D1`
- Executable ProductVersion: `1.2.4+5e883920f502ad13489f6f83081066c473111e84`
- Source release commit: `5e883920f502ad13489f6f83081066c473111e84`
- Authenticode: unsigned; verify the published SHA256 before running
