# Changelog

All notable changes to WinNUT-ng are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow [Semantic Versioning](https://semver.org/). Dates are in UTC.

## [Unreleased]

### Security
- A pinned server certificate is now enforced. Before, a different certificate was still accepted if a trusted certificate authority had signed it, or if "allow untrusted certificates" was on. Now only the pinned certificate is accepted. "Test connection" can still read a changed certificate so you can trust it again.

### Added
- The README explains how to get past the Windows SmartScreen warning (releases aren't code-signed) and how to check a download against the SHA-256 hash in the release notes.

## [3.0.0-alpha.2] - 2026-12-02

### Changed
- Update checks look for releases on [dmang-dev/winnut-ng](https://github.com/dmang-dev/winnut-ng) instead of `nutdotnet/WinNUT-Client`.
- A build that is itself a prerelease is now offered newer prereleases, even with "Include prereleases" turned off.
- The About window, and the Help and About links shown for WinNUT-ng in Windows' installed-apps list, point to this repository. The About window keeps a link to the original WinNUT-Client.

### Fixed
- The installer now replaces an installed prerelease. Before, it installed a second copy next to it, because every 3.0.0 prerelease has the same MSI version.

## [3.0.0-alpha.1] - 2026-12-02

First preview of WinNUT-ng, a rewrite of [WinNUT-Client](https://github.com/nutdotnet/WinNUT-Client) 2.x in C# on .NET 10 with a WPF Fluent interface.

### Added
- Monitor several UPSes at once, and choose which ones power this computer.
- STARTTLS encryption, with optional SHA-256 certificate pinning.
- Shutdown when the UPS reports a low battery or the server orders a forced shutdown (FSD), as well as on charge and runtime limits. The countdown can be postponed once.
- Test mode, which runs the whole countdown without shutting down.
- Optional NUT `LOGIN`, so the NUT primary waits for this computer before cutting power.
- Light, dark and system themes, gauges that scale to the UPS's rated values, and a tray icon that shows charge and state.
- A variables browser with descriptions from the server, and CSV/TSV export.
- Settings import from WinNUT-Client 2.x on first run.
- Translations: German, French, Russian, Ukrainian, Simplified Chinese and Traditional Chinese.
- x64 and ARM64 MSI installers and portable builds. You don't need to install .NET.
- FakeUpsd, a simulated `upsd` for trying the app without a UPS.

### Changed
- Settings are stored in `%APPDATA%\WinNUT-ng\settings.json` instead of `user.config`. Passwords are encrypted with DPAPI for your Windows account.
- Connections are asynchronous, with timeouts and automatic reconnect, so a slow server no longer freezes the window.
- Logs are written to one file per day, and old files are deleted after a set number of days.

### Known issues
- This build checks for updates on `nutdotnet/WinNUT-Client`, so it never finds WinNUT-ng releases. Download 3.0.0-alpha.2 by hand.

[Unreleased]: https://github.com/dmang-dev/winnut-ng/compare/v3.0.0-alpha.2...HEAD
[3.0.0-alpha.2]: https://github.com/dmang-dev/winnut-ng/compare/v3.0.0-alpha.1...v3.0.0-alpha.2
[3.0.0-alpha.1]: https://github.com/dmang-dev/winnut-ng/releases/tag/v3.0.0-alpha.1
