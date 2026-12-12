# Changelog

All notable changes to Dryline will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.1.0] - 2026-12-12

Initial public preview release for Windows 10 (19041+) and Windows 11 x64.

### Added
- **Retractable physical clothesline**: Non-activating top-edge overlay (`WS_EX_NOACTIVATE`) with catenary curve, spring-damped card motion, click-through gaps, outside-click dismissal, horizontal scrolling, and pull-to-break batch discard with full-screen gravity animation.
- **Built-in fast region capture (`Alt+A`)**: Instant freeze-frame across monitors, Space-toggled window boundary snapping, Space-held selection panning, zoomed pixel loupe, and `C` HEX color picker.
- **Opt-in external image sources**: Independent opt-in for watching a chosen screenshot folder and monitoring clipboard images (with Windows privacy exclusion flags honored and tray pause/resume).
- **Card workflow**: Single-click copy, double-click lightbox preview, long-press/menu floating always-on-top Hold window (wheel zoom, `Ctrl+Wheel` opacity, resilient copy/return even after eviction), Pin to left of knot (eviction-proof), multi-select (`Ctrl`/`Shift` click), OLE multi-format drag-and-drop, Save as PNG export, and session-wide batch undo.
- **Local offline OCR search (`Ctrl+Alt+K`)**: Background `Windows.Media.Ocr` indexing respecting Windows user profile languages, live filtering, `Enter` to copy top match, and clear empty/indexing/missing-pack status feedback.
- **Adaptive theme & localization**: System-following Light/Dark themes and Simplified Chinese / English UI.
- **Preferences & data control**: Customizable shortcuts (with duplicate check, conflict notice, and Backspace to clear), configurable trigger mode (Short Dwell / Edge Push) and capacity presets, one-click **Clear local history**, and an **Uninstall Dryline** flow for standalone builds.

### Known Limitations
- Preview executables on GitHub Releases are currently **unsigned** (Windows SmartScreen may prompt on first run).
- Tested on Windows 11 x64; ARM64 builds are not yet published or verified.
- Local OCR requires at least one installed Windows OCR language pack and official Microsoft support for `Windows.Media.Ocr` targets packaged apps (works on most desktop Windows x64 setups, but is not guaranteed on all configurations).
