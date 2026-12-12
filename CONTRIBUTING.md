# Contributing to Dryline

Thank you for your interest in contributing to Dryline!

## Design Principles

- **Visual guidance first, leave discovery to the user**: Prefer material depth, clear typography, subtle motion, and hover states over instructional banners.
- **Occam's Razor**: Every button, badge, setting, and overlay must earn its place. Keep the clothesline clean and focused on screenshots and images (no text/URL clipboard history, cloud accounts, or telemetry).

## Prerequisites

- **OS**: Windows 10 (build 19041+) or Windows 11 (x64)
- **SDK**: [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (matching `global.json`)

## Building & Testing Locally

```powershell
# Build Release configuration
.\scripts\build.ps1 -Configuration Release

# Run all 5 automated test suites (fully isolated, never touches your personal Dryline data)
.\scripts\test.ps1 -Configuration Release -NoBuild

# Launch the development build (refuses to run if another Dryline instance is active)
.\scripts\run.ps1 -Configuration Release
```

### Important Safety Notes for Contributors

- **Personal data isolation**: Normal execution (`run.ps1`) uses `%LOCALAPPDATA%\Dryline`. Quit any personal Dryline instance from the tray before testing development builds.
- **Automated tests are isolated**: All test projects under `tests/` use temporary directories, synthetic images, isolated single-instance mutexes, and mock recycle destinations.
- **Headless diagnostics**: Running `.\scripts\verify-platform.ps1` calls `--verify-platform`, which captures a 400×240 sample from the top-left corner of your primary monitor into a temporary directory (deleted immediately after verification).
- **Interactive native hit-test & capture checks**: Set `$env:DRYLINE_TEST_NATIVE_HIT = "1"` before running `Dryline.Platform.Tests` on an unlocked Windows desktop to additionally run native `WindowFromPoint` click-through and layered-window capture assertions.

## Architecture Overview

Dryline uses a strict four-layer separation:

- `src/Dryline.Core` (`net10.0`): Pure domain models, clothesline store/undo invariants, trigger state machine, spring/catenary/rope physics, and OCR text normalization (zero UI or Win32 dependencies).
- `src/Dryline.ViewModel` (`net10.0`): UI state orchestration, source session gating, OCR queue, and selection logic (depends only on `Core`).
- `src/Dryline.Platform` (`net10.0-windows10.0.19041.0`): Win32/WinRT adapters for monitors/DPI, raw input top-edge detection, fullscreen suppression, GDI screen capture, clipboard listener, folder watcher, OLE drag-and-drop, Windows OCR, JSON persistence, local storage, and tray icon.
- `src/Dryline.App` (`net10.0-windows10.0.19041.0`, WPF): Application host, non-activating clothesline overlay, region capture window, Hold/Preview windows, and preferences UI.

## Submitting Pull Requests

1. Keep changes focused and atomic; follow [Conventional Commits](https://www.conventionalcommits.org/) (`feat:`, `fix:`, `perf:`, `refactor:`, `test:`, `docs:`).
2. Add or update unit/lifecycle tests covering behavior changes and edge cases.
3. Verify `.\scripts\build.ps1 -Configuration Release` (0 warnings, 0 errors) and `.\scripts\test.ps1 -Configuration Release -NoBuild` pass cleanly before opening a PR.
4. For UI or interaction changes, include a short screen recording or before/after screenshots using clean synthetic content.
