# Palera1n Windows launcher snapshot

This directory versions the release-critical Windows launcher that is staged as
`toolchain\windows\palera1n.ps1` by `tools\bundle-release.ps1`.

- Snapshot date: 2026-08-13
- Source: `Palera1n-Windows/windows/palera1n.ps1` local toolchain checkout
- SHA256 (normalized UTF-8/LF release form): `E7E83B578242651263CC69D89B200772E628EDCE4231DB9DFD446AF26025E6D1`
- Live verification: `session-20260813-135755.log`

The verified PongoOS fast path starts palera1n immediately for USB PID `4141`
while the elevated usbipd bridge attaches in parallel. This avoids losing the
short-lived Pongo session to the launcher's normal 750 ms `lsusb` visibility
preflight.

The release bundler intentionally uses this tracked snapshot instead of a
machine-local launcher copy, preventing uncommitted toolchain drift from entering
published archives.
