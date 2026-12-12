<div align="center">
  <img src="assets/dryline-icon.png" width="104" alt="Dryline">
  <h1>Dryline</h1>
  <p>Hang recent screenshots along the top of your screen. Drag the one you need straight into your document.</p>
  <p><strong>Windows 10/11 x64 · 100% Local · Offline OCR · No Accounts or Telemetry</strong></p>
  <p>English · <a href="README.zh-CN.md">简体中文</a> · <a href="https://github.com/issacsmit/Dryline/releases">Download v0.1.0</a></p>
</div>

https://github.com/user-attachments/assets/f7d9e7d6-1f20-4303-a39b-d9207e470e06

<p align="center"><sub>Region capture with pixel loupe, top-edge clothesline reveal, quick preview, floating Hold window, and pull-to-break discard.</sub></p>

## What It Solves

When you take several screenshots in a row — an error dialog, a settings page, a reference UI — you rarely paste them in the exact order you captured them. Dryline keeps recent captures hanging on a retractable clothesline at the top edge of your screen, so you can reach back for an earlier image and drag it straight into your editor without opening folders or losing keyboard focus.

Built natively for Windows with C#, .NET 10, and WPF.

## Highlights

- **Non-activating top-edge clothesline**: Rest the pointer at the top center of any monitor (or press `Ctrl+Alt+T`) to pull down your captures without stealing focus from the active window; clicking empty gaps between cards passes straight through to the app underneath
- **Built-in fast region capture (`Alt+A`)**: Instant freeze-frame across monitors, `Space` to toggle window snapping or pan while dragging, zoomed pixel loupe, and `C` to copy pixel HEX color
- **Works alongside your existing screenshot tools**: Screenshot folder watching and clipboard image monitoring are independent opt-ins (both off by default) and can be paused or resumed anytime from the tray
- **Physical, tactile card workflow**: Single-click to copy, double-click for borderless lightbox preview, long-press to float an always-on-top Hold window (wheel zoom + `Ctrl+Wheel` opacity), Pin to protect from eviction, and pull down the rope to discard unpinned cards in one batch with undo
- **Local offline OCR search (`Ctrl+Alt+K`)**: Indexes text locally via Windows OCR respecting your system language order; press `Enter` to copy the top match and retract
- **Adaptive theme & bilingual UI**: Follows Windows Light/Dark themes and Simplified Chinese / English automatically
- **Zero idle overhead**: Renders at 0 FPS when retracted; no accounts, no cloud sync, no telemetry

## Download (Preview)

- **Latest release**: [GitHub Releases (`v0.1.0`)](https://github.com/issacsmit/Dryline/releases)
- **Supported OS**: Windows 10 (build 19041+) and Windows 11 (**x64**). ARM64 is not included or verified in this preview.
- **Self-contained**: `Dryline-0.1.0-win-x64.zip` and `Dryline-0.1.0-win-x64.exe` bundle the .NET 10 desktop runtime — no separate runtime installation required.

> [!NOTE]
> **Preview caveats**
> - Preview executables on GitHub Releases are currently **unsigned**. Windows SmartScreen may show a warning on first launch; verify file integrity against `SHA256SUMS.txt` on the release page.
> - Local text search uses `Windows.Media.Ocr` and requires an installed Windows OCR language pack. Microsoft officially targets packaged apps for `Windows.Media.Ocr`, so OCR availability is not guaranteed on every unpackaged Windows setup (capture, drag-and-drop, and pinning work independently).

## Quick Start & Shortcuts

1. Launch Dryline and click **Take a screenshot** (or press **Alt+A**) to capture a region — it hangs directly on the top clothesline. Press **Esc** or right-click to cancel.
2. Take a second capture. Rest the pointer at the top center of your screen (or press **Ctrl+Alt+T**) to pull the line down and grab the first screenshot.
3. **Single-click** to copy, **double-click** to preview, **long-press** to float on top, or **drag** straight into a document, browser, chat app, or Explorer.

| Action | Shortcut / Gesture |
| --- | --- |
| Capture region | `Alt+A` (`Space` before drag snaps windows; hold `Space` while dragging to pan; `C` copies pixel HEX) |
| Show / hide clothesline | Rest cursor at top center, press `Ctrl+Alt+T`, or click the tray icon |
| Search screenshot text (local OCR) | `Ctrl+Alt+K` (`Enter` copies the top match) |
| Copy image | Single-click card |
| Quick preview | Double-click card, or hover + `Space` (`Esc` / `Space` / click backdrop to dismiss) |
| Float on top (Hold window) | Long-press card or right-click → **Float on Top** (wheel to zoom, `Ctrl+Wheel` for opacity) |
| Pin (immune to auto-eviction) | Right-click card → **Pin to Left** |
| Multi-select | `Ctrl+Click` / `Shift+Click` for batch drag or removal |
| Discard a card / clear unpinned batch | Middle-click card, or pull the rope between cards downward until it snaps |
| Undo last removal or unpin | Right-click tray icon → **Undo Last Action** (or `Ctrl+Z` when the line has focus) |
| Export an independent copy | Right-click card → **Save as…** |
| Preferences / Pause intake / Quit | Right-click the system tray icon |

*Tip:* Press `Alt+A` while the clothesline is open to include it in your capture; press `Ctrl+Alt+T` to retract it first if you only want what is underneath.

## Privacy & Local Data

Dryline runs **100% locally** — no accounts, no cloud sync, no analytics.

- **Opt-in external sources**: Screenshot folder watching and clipboard image monitoring are both **off by default**. Enable either, both, or neither in Preferences, and pause/resume anytime from the tray. When clipboard monitoring is enabled, Windows privacy exclusion flags are respected.
- **Local retention**: Keeps the latest **24 unpinned screenshots** across restarts by default (configurable up to `48` or `Unlimited`), plus all pinned cards. Auto-evicted and manually removed managed images go to the **Windows Recycle Bin**. Export anything you want to keep permanently with **Save as…**.
- **Storage location**: Standalone builds store managed images, local OCR index (`index.json`), settings (`settings.json`), and rotating logs (`logs\`, 7-day retention) under `%LOCALAPPDATA%\Dryline`.
- **Clear history & Uninstall**:
  - Open **Tray → Preferences → Local Data & Uninstall → Clear local history…** to permanently delete all Dryline-managed screenshots (including pinned items), OCR indexes, and backups without touching the Recycle Bin, your original screenshot folder, or exported copies.
  - Open **Tray → Preferences → Uninstall Dryline…** to remove the startup entry, delete `%LOCALAPPDATA%\Dryline`, reveal `Dryline.exe` in Explorer for deletion, and exit cleanly.

## Build from Source

Requires Windows 10 (19041+) or Windows 11 (x64) and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
.\scripts\build.ps1 -Configuration Release
.\scripts\test.ps1 -Configuration Release -NoBuild
.\scripts\run.ps1 -Configuration Release
```

Publish a standalone self-contained x64 executable to `publish\Dryline-win-x64\Dryline.exe`:

```powershell
.\scripts\publish.ps1 -Runtime win-x64 -SelfContained
```

See [CONTRIBUTING.md](CONTRIBUTING.md) for architecture details and contributor guidelines, and [SECURITY.md](SECURITY.md) for privacy boundaries and vulnerability reporting.

## License & Acknowledgments

Dryline is licensed under the [MIT License](LICENSE).

The retractable clothesline metaphor is inspired by [Tendedero](https://github.com/alejandrobujan/tendedero) for macOS. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for full notices and boundaries.
