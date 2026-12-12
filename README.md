# Dryline

English | [简体中文](README.zh-CN.md)

**Hang recent screenshots along the top of your screen. Drag the one you need straight into your document when you reach that step.**

Dryline is a native Windows desktop screenshot tool built with C#, .NET 10, and WPF. Capture regions yourself or opt in to catching images from your existing screenshot workflow, then pull them down from the top edge without stealing focus from the app you are working in.

<!-- Add a short demo GIF or MP4 recorded with clean synthetic content here before announcing publicly -->

## Download (Preview)

- **Latest release**: [GitHub Releases (`v0.1.0`)](https://github.com/issacsmit/Dryline/releases)
- **Platform**: Windows 10 (build 19041+) and Windows 11 (**x64**). ARM64 is not included or verified in this preview.
- **Self-contained**: `Dryline-0.1.0-win-x64.zip` / `Dryline-0.1.0-win-x64.exe` bundle the .NET 10 desktop runtime — no separate runtime installation required.

> [!NOTE]
> **Preview caveats**
> - Preview executables on GitHub Releases are currently **unsigned**. Windows SmartScreen may show a warning on first launch; verify file integrity against `SHA256SUMS.txt` on the release page.
> - Local text search uses `Windows.Media.Ocr` and requires an installed Windows OCR language pack. Microsoft officially targets packaged apps for `Windows.Media.Ocr`, so OCR availability is not guaranteed on every unpackaged Windows setup (capture, drag-and-drop, and pinning work independently).

## Quick Start

1. Launch Dryline and click **Take a screenshot** (or press **Alt+A**). Drag to capture a region — it hangs directly on the top clothesline. Press **Esc** or right-click to cancel.
2. Take a second capture. Rest the pointer at the top center of your screen (or press **Ctrl+Alt+T**) to pull the line down and grab the first screenshot.
3. **Single-click** a card to copy, **double-click** to preview, **long-press** (or right-click → **Float on Top**) to pin a floating reference window, or **drag** directly into an editor, browser, chat app, or Explorer.

### Shortcuts & Gestures

| Action | Shortcut / Gesture |
| --- | --- |
| Capture region | `Alt+A` (press `Space` before dragging to snap windows, hold `Space` while dragging to pan, press `C` to copy pixel HEX) |
| Show / hide clothesline | Rest cursor at top center, press `Ctrl+Alt+T`, or click the tray icon |
| Search text inside screenshots (local OCR) | `Ctrl+Alt+K` (press `Enter` to copy the top match) |
| Copy image | Single-click card |
| Quick preview | Double-click card, or hover + `Space` (`Esc` / `Space` / backdrop click to close) |
| Float on top (Hold window) | Long-press card or right-click → **Float on Top** (wheel to zoom, `Ctrl+Wheel` for opacity) |
| Pin (immune to auto-eviction) | Right-click card → **Pin to Left** |
| Multi-select | `Ctrl+Click` / `Shift+Click` for batch drag or removal |
| Discard a card / clear unpinned batch | Middle-click card, or drag the rope between cards downward until it snaps |
| Undo last removal or unpin | Right-click tray icon → **Undo Last Action** (or `Ctrl+Z` when the line has focus) |
| Export an independent copy | Right-click card → **Save as…** |
| Preferences / Pause intake / Quit | Right-click the system tray icon |

*Tip:* Press `Alt+A` while the line is open to include the clothesline in your capture; press `Ctrl+Alt+T` to retract it first if you only want what is underneath. Clicking empty space between cards passes clicks through to the window below while retracting the line.

## Privacy & Local Data

Dryline runs **100% locally** — no accounts, no cloud sync, no telemetry.

- **Opt-in external sources**: Screenshot folder watching and clipboard image monitoring are both **off by default**. Enable either, both, or neither in Preferences, and pause/resume anytime from the tray menu. When clipboard monitoring is enabled, Windows privacy exclusion flags are respected.
- **Local retention**: By default, Dryline keeps the latest **24 unpinned screenshots** across restarts (configurable up to `48` or `Unlimited`), plus any pinned cards. Auto-evicted and manually removed managed images are sent to the **Windows Recycle Bin**. Export anything you want to keep permanently with **Save as…**.
- **Storage location**: Unpackaged builds store managed images, local OCR index (`index.json`), settings (`settings.json`), and rotating logs (`logs\`, 7-day retention) in `%LOCALAPPDATA%\Dryline`.
- **Clear history & Uninstall**:
  - Open **Tray → Preferences → Local Data & Uninstall → Clear local history…** to permanently delete all Dryline-managed screenshots (including pinned items), OCR indexes, and backups while leaving the Recycle Bin, your original screenshot folder, and exported copies untouched.
  - Open **Tray → Preferences → Uninstall Dryline…** to remove the launch-at-startup entry, delete `%LOCALAPPDATA%\Dryline`, reveal `Dryline.exe` in Explorer for deletion, and exit cleanly.

## Build from Source

Requires Windows 10 (19041+) or Windows 11 (x64) and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
.\scripts\build.ps1 -Configuration Release
.\scripts\test.ps1 -Configuration Release -NoBuild
.\scripts\run.ps1 -Configuration Release
```

To publish a standalone self-contained x64 executable to `publish\Dryline-win-x64\Dryline.exe`:

```powershell
.\scripts\publish.ps1 -Runtime win-x64 -SelfContained
```

See [CONTRIBUTING.md](CONTRIBUTING.md) for architecture details and contributor guidelines, and [SECURITY.md](SECURITY.md) for privacy boundaries and vulnerability reporting.

## License & Acknowledgments

Dryline is licensed under the [MIT License](LICENSE).

The retractable clothesline metaphor is inspired by [Tendedero](https://github.com/alejandrobujan/tendedero) for macOS. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for full notices and boundaries.
