# Security Policy

## Supported Versions

Security fixes are provided for the latest release on the `main` branch.

| Version | Supported |
| --- | --- |
| `0.1.x` | Yes |

## Local Data & Privacy Model

Dryline is designed to operate locally on your Windows PC without user accounts, cloud sync, or telemetry:

- **Optional intake**: Screenshot folder watching and clipboard image monitoring are both **off by default** and require explicit opt-in.
- **Clipboard privacy markers**: When clipboard image monitoring is enabled, Dryline honors Windows privacy exclusion formats (`ExcludeClipboardContentFromMonitorProcessing` and `CanIncludeInClipboardHistory`).
- **Local storage**: Unpackaged builds store managed screenshots, OCR text index (`index.json` and `index.json.bak`), preferences (`settings.json`), and diagnostic logs (`logs\dryline-YYYYMMDD.log`) under `%LOCALAPPDATA%\Dryline`.
- **Plaintext OCR & logs**: `index.json` contains recognized OCR text in plaintext; diagnostic logs may contain local file paths and exception details. **Never attach raw `index.json`, full logs, or sensitive screenshots to public GitHub issues.**
- **Data cleanup**: You can clear all local screenshots and OCR indexes from **Preferences → Local Data & Uninstall → Clear local history…**, or remove all local data and startup entries via **Uninstall Dryline…**.

## Reporting a Vulnerability

If you discover a security or privacy vulnerability (for example, unauthorized file access, privacy-marker bypass, path traversal, or unintended data persistence):

1. **Please do not open a public GitHub issue.**
2. Use [GitHub Private Vulnerability Reporting](https://github.com/issacsmit/Dryline/security/advisories/new) to report it privately.
3. Include affected version, Windows version, reproduction steps, and impact. Use synthetic images rather than real personal screenshots.

We will acknowledge reports as soon as possible and coordinate a fix before public disclosure.
