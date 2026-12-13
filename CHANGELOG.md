# Changelog

All notable changes to WinNUT-ng are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow [Semantic Versioning](https://semver.org/). Dates are in UTC.

## [Unreleased]

## [3.11.1] - 2026-12-13

Urgent events stand out on ntfy and Gotify, and the update log names the key that signed the release. It is also the first release that 3.11.0 updates to with its signature checked.

### Changed
- **ntfy and Gotify presets** raise the priority of urgent events (low battery, overload, a forced shutdown, shutting down), as Pushover's already did: ntfy sends a `Priority` header, high (4) for urgent events and default (3) otherwise, and Gotify 8 or 5. An action made from the earlier preset keeps its settings; pick the preset again under **Start from** to get the new one.

### Added
- **The update log names the signing key:** **Update now** and the service log that a release's signature is valid and the fingerprint of the key that made it, or why they refused the release.
- **`{priority:4:3}`** in webhook, email and SSH templates writes the first value for an urgent event and the second otherwise, for services that number their priorities in their own way. New text in all 25 languages.

## [3.11.0] - 2026-12-13

Trusted updates and fewer false alarms. From this release on, WinNUT-ng installs an update only if it is signed. 3.10 and older can't check signatures, so they update to 3.11.0 as before.

### Added
- **Signed releases:** each release now has `SHA256SUMS`, the SHA-256 of its files, and `SHA256SUMS.sig`, an SSH signature of it made with a key that never goes to GitHub. **Update now** and the service's automatic updates install a release only if the signature is valid, by a key WinNUT-ng carries, and the file matches the signed SHA-256 as well as GitHub's. Someone who takes over the GitHub account can still publish a release, but WinNUT-ng won't install it. A release that isn't signed, or whose signature doesn't check out, is refused with a message that says what to do; the README explains how to check a download by hand. New text in all 25 languages.
- **Status flags to ignore**, per UPS, for a UPS that reports flags that aren't true, such as the *replace battery* (`RB`) and `ALARM` that NUT for Windows 2.8.5's `winhid` reads from some APC Back-UPS models. `RB`, `ALARM`, `OVER`, `BYPASS`, `CHRG` and `DISCHRG` can be ignored; the flags that decide a shutdown can't. An ignored flag raises no event, notification, action or Event Log entry; the main window shows it as ignored, and MQTT, Prometheus and `--status` still report the status as the UPS sent it. When a UPS says *No battery installed!* with its battery charged, the main window points to the setting. New text in all 25 languages.

## [3.10.0] - 2026-12-13

Other machines, VMs and more ways to be told. It is the same as 3.10.0-rc.4; the details are in the release candidates' entries below.

- **SSH command action:** runs a command on another machine, for example to shut down a NAS on the same UPS.
- **Hyper-V guests:** in service mode, saves or shuts down this computer's virtual machines at the end of the countdown.
- **Webhook presets** for Telegram, Pushover and Microsoft Teams, with a priority for urgent events.
- **`--status [--json]`** for scripts, and `/status.json` on the Prometheus listener.
- **History chart zoom.**
- Fixes from testing on a real install and a real UPS: power coming back reported as `CAL`, your own settings in service mode, battery dates, *replace battery* reported once, and **Update now** in service mode and at the permission prompt.

## [3.10.0-rc.4] - 2026-12-07

**Update now** fixed for service mode and for the installer's permission prompt. rc.3 wasn't published; its fix is below.

### Changed
- **Update now in service mode** asks the service to install the update, the way it installs its automatic updates: no Windows permission prompt and no installer window, which could open unseen behind other windows and leave the update waiting. That happened on a real upgrade from 3.6.0: the installer sat at the permission prompt until its window was closed. The service installs only the newest official release above its own version, after checking its SHA-256 checksum, and only for an administrator's account (elevated or not); a standard user, or an older service, gets the installer as before.
- **Update now without the service** lets the installer come to the front, so that Windows' permission prompt opens on top instead of only flashing on the taskbar, and the banner says that the prompt is coming and where to look for it. New text in all 25 languages.

## [3.10.0-rc.3] - 2026-12-07

One fix found by pulling the plug on a real UPS. Everything else is as in rc.2.

### Fixed
- **Power back, reported as `CAL`:** with NUT's `onlinedischarge_calibration` option, a UPS that says it is discharging while on mains reports `CAL` in place of `OL`, so it came back from an outage without ever reporting `OL`. WinNUT-ng then didn't see mains return: **Power restored** wasn't raised, and a shutdown countdown already running wouldn't have been called off. `CAL` without `OB` now counts as on mains. Found by pulling the plug of an APC Back-UPS XS 1500M behind NUT for Windows 2.8.5.

## [3.10.0-rc.2] - 2026-12-07

Fixes found while testing rc.1 on a real install. The new features are as in rc.1 below.

### Fixed
- **Service mode:** your own settings changed in **Settings** (theme, language, notifications, display and updates, such as **Include pre-releases**) were lost. The elevated settings window saved them, but the app in the tray kept its older ones and wrote them back when it checked for updates or closed. It now takes them as saved, and applies the theme at once.
- **Battery age:** a `battery.date` earlier than when the battery or the UPS was made, or APC's "not set" date 2001/09/25, is passed over for `battery.mfr.date`. An APC Back-UPS made in 2024 showed a battery 25 years old.
- **Replace battery** is reported once while the UPS keeps saying so, not again whenever the monitor reconnected, the settings were saved or the service restarted. It is reported again if the flag goes away and comes back. Saving the settings also no longer repeats **On battery** for a UPS that is still on battery.

## [3.10.0-rc.1] - 2026-12-07

### Added
- **SSH command action:** runs a command on another machine, for example to shut down a NAS or a second computer on the same UPS when this computer's countdown starts. It logs in with a private key or a password, runs only once the server's host key is trusted in Settings and refuses a changed key. Presets for Linux or a NAS, Synology and Windows with OpenSSH.
- **Hyper-V guests:** in service mode, **Shutdown → Hyper-V virtual machines** saves or shuts down this computer's guests, all or named ones, at the end of the countdown, and waits for them up to a time limit.
- **Webhook presets** for Telegram, Pushover and Microsoft Teams, and the placeholder `{priority}` (`WINNUTNG_PRIORITY` for programs), 1 for urgent events.
- **`--status [--json]`** prints the UPSes' state and this computer's from the running app or service, with an exit code for scripts; the same JSON is at `/status.json` on the Prometheus listener.
- **History chart zoom:** drag across the chart to zoom in, double-click to zoom out.
- **Translations** of the new strings into all 24 languages.

### Fixed
- Screen readers read the webhook presets by name, and the **Start from** list by its label.

## [3.9.0] - 2026-12-07

What happens once the power returns: starting this computer again, Wake-on-LAN and the Windows Event Log. It is the same as 3.9.0-rc.1; the details are in that entry below.

- **Start again after an outage:** asks the UPS to turn its output off and on again once mains is back, so a computer that shut down on battery starts again. Off by default, per UPS.
- **Wake-on-LAN action:** wakes other computers, by default 5 minutes after the power is restored.
- **Windows Event Log:** power, connection and shutdown events and failed actions also go to the Application log.

## [3.9.0-rc.1] - 2026-12-06

Includes 3.8.0 (battery health and energy use), which was released on its own afterwards.

### Added
- **Energy:** a new **Energy** tab in History shows the kWh each UPS delivered per day and per month, from its watts (measured, or estimated from the load and rated power and marked so), with the cost when a price per kWh is set under **Settings → Display**. The days are kept for two years and export to CSV.
- **Energy for Home Assistant and Prometheus:** an MQTT **Energy** sensor that Home Assistant's Energy dashboard accepts, and the counter `winnutng_ups_energy_joules_total`.
- **Battery health:** a new **Battery** tab in History shows each battery's age (from a date you enter, or the one the UPS reports), when to replace it, its last test, and how fast the charge fell in a recent outage compared with an earlier one at a similar load.
- **Battery reminder:** **Settings → UPSes → Remind me to replace it** after 2 to 10 years. The reminder appears in Recent events and as a notification, every 30 days until a new date is entered, and actions can run on it.
- **Outage records** keep the charge at both ends and the average load, and the outage CSV has them.
- **Start again after an outage:** **Settings → UPSes → Start this computer again when the power returns**. Before shutting down or hibernating for a power problem, WinNUT-ng asks each UPS that powers this computer to turn its output off after a delay (2 minutes by default) and on again once mains is back (`shutdown.return`), so a computer with "restore on AC power loss" starts again. The UPS's answer appears in Activity, and actions can run on it. Test mode only logs it (upstream discussion #95).
- **Wake-on-LAN action:** wakes other computers by MAC address, by broadcast on every local network or to an address you enter. A new one runs 5 minutes after the power is restored.
- **Windows Event Log:** power, connection and shutdown events, the power action and failed actions also go to the Application log under the source WinNUT-ng, with event IDs by kind. The installer registers the source; **Settings → General → Logging** turns it off.
- **Translations** of the new strings into all 24 languages.

### Changed
- A waiting **Power restored** action is called off when the power fails again before its wait is over, if it is set to be called off.

## [3.8.0] - 2026-12-07

Battery health and energy use. It is the same as 3.8.0-rc.1, and its changes are listed under 3.9.0-rc.1 above, which included it.

## [3.8.0-rc.1] - 2026-12-07

Published after 3.9.0-rc.1, which already included it.

### Added
- **Energy:** a new **Energy** tab in History with the kWh each UPS delivered per day and per month, and the cost when a price per kWh is set; an MQTT **Energy** sensor for Home Assistant and the Prometheus counter `winnutng_ups_energy_joules_total`.
- **Battery health:** a new **Battery** tab in History with each battery's age, when to replace it, its last test and how fast the charge fell in a recent outage, and a reminder to replace it after 2 to 10 years.
- **Outage records** keep the charge at both ends and the average load.
- **Translations** of the new strings into all 24 languages.

## [3.7.0] - 2026-12-07

A power policy for setups with several UPSes, and planned shutdowns. It is the same as 3.7.0-rc.1; the details are in that entry below.

- **Groups of UPSes:** shut down as soon as one named group of UPSes can no longer carry the computer.
- **An action per UPS:** hibernate, sleep or shut down, per UPS.
- **Scheduled shutdown and restart** at set times on chosen days.

## [3.7.0-rc.1] - 2026-12-06

### Added
- **Groups of UPSes:** a third choice under **Shutdown → Several UPSes**, for setups like "shut down when both A and B, or C, can no longer carry the computer". UPSes in a named group back each other up; a UPS in no group is a group of its own; the computer shuts down as soon as one group can't carry it.
- **An action per UPS:** a UPS that powers this computer can hibernate, sleep or shut down instead of the default. When several UPSes start the shutdown together, the most thorough action wins.
- **Scheduled shutdown and restart:** shut down, restart, hibernate or sleep at set times on chosen days, with the countdown window, Postpone, Cancel and the pre-shutdown actions. A schedule missed while the computer was off doesn't run late, and a power event during a scheduled countdown takes over from it. Restart is new, and only for schedules.
- **Translations** of the new strings into all 24 languages.

## [3.6.0] - 2026-12-06

WinNUT-ng now reports to MQTT, with Home Assistant discovery, and to Prometheus. It is the same as 3.6.0-rc.1; the details are in that entry below.

- **MQTT:** each UPS's values and this computer's shutdown state, with a device per UPS and one for the computer in Home Assistant.
- **Prometheus:** a `/metrics` endpoint with nut_exporter's metric names, so its dashboards work.
- Both run in the service in service mode, and both are off until you turn them on in **Settings → Integrations**.

## [3.6.0-rc.1] - 2026-12-06

### Added
- **MQTT:** each UPS's values and this computer's shutdown state (idle, countdown, shutting down) go to an MQTT broker, retained, with a last will that says when WinNUT-ng is gone. Home Assistant discovery adds a device for the computer and one per UPS. TLS and a login, with the password encrypted like the UPS passwords. **Settings → Integrations**.
- **Prometheus:** an optional `/metrics` endpoint, on this computer only unless opened to the network, with the metric names, port and path of nut_exporter, so its dashboards work, plus WinNUT-ng's own (shutdown state, connection, watts, times left).
- MQTT and Prometheus run in the service in service mode, so they report with nobody logged on. FakeUpsd's `--mqtt` runs a small broker that prints what arrives.
- **NutSharp:** the NUT protocol library is now its own NuGet package, `NutSharp` (for .NET 8 and 10, GPL-3.0-or-later), versioned on its own. For developers: the project, assembly and namespace moved from `WinNutNg.Nut` to `NutSharp`. It isn't on nuget.org yet.

## [3.5.0] - 2026-12-06

WinNUT-ng now keeps a history chart and an event log, and shows how long the NUT server has left on battery. It is the same as 3.5.0-rc.1; the details are in that entry below.

- **History:** charge, runtime, load and input voltage over the last day, week or month, with outages shaded.
- **Event log:** kept for a year, filterable and exportable to CSV.
- **The NUT server's time left** beside this computer's, with a warning in Settings when this computer could go second.

## [3.5.0-rc.1] - 2026-12-06

### Added
- **History window:** a **History** button opens a chart of charge, runtime, load and input voltage per UPS over the last 24 hours, 7 days or 30 days, with the time on battery shaded and a count of outages and time on battery. Readings are recorded every minute (every 10 seconds on battery) and kept for 35 days, up to 100 MB.
- **Event log:** power, connection and shutdown events and what event actions did are kept across restarts for a year, filterable by UPS, period, type and text, and exportable to CSV. **Show all** beside Recent events opens it. The outage history is the window's third tab.
- **The NUT server's time left** (upstream #244): a per-UPS setting for when the server shuts itself down on battery, as many NAS boxes do. On battery, the main window and the tray tooltip show about how long this computer and the server have left, and Settings warns when this computer's limits could let the server go first.

## [3.4.0] - 2026-12-06

WinNUT-ng can now control the UPS: run its commands, change its settings and test the battery on a schedule. 3.3.0 had a release candidate but no stable release, so 3.4.0 also brings its easier setup: the first-run setup with the search for NUT servers, demo mode, and settings imports for many computers (see 3.3.0-rc.1 below). It is the same as 3.4.0-rc.1.

- **Commands:** battery tests, the beeper, calibration and the rest of what the UPS offers, with the risky ones asking first.
- **Changing values** the UPS lets clients change, checked against what it accepts.
- **A scheduled battery test** every week, two weeks, month or three months.
- **Setup, demo mode and settings imports** from 3.3.0-rc.1.

## [3.4.0-rc.1] - 2026-12-06

### Added
- **Commands:** a new window lists what the UPS can do, the common commands first: battery tests, the beeper, calibration. Commands that turn off the power or run the battery down are marked and ask first. With NUT 2.8.0 or later it shows whether the UPS carried the command out, not just whether the server passed it on.
- **Changing values:** variables the UPS lets clients change have a pencil button in Variables. The dialog offers the values the UPS accepts, or its range or length, and checks the new value before sending it.
- **Logins for commands:** when the UPS has no login, or the server refuses it, WinNUT-ng asks for one and names the `upsd.users` line it needs (`instcmds = …` or `actions = SET`). A login typed in is kept only until WinNUT-ng closes. In service mode, using the service's stored login needs administrator rights.
- **Scheduled battery test:** every week, two weeks, month or three months at an hour you pick, only while the UPS is on mains with at least 90 % charge and no shutdown is pending. The result appears in Recent events, and actions can send it.

## [3.3.0-rc.1] - 2026-12-04

### Added
- **Setup:** the first time WinNUT-ng starts without a UPS (in tray mode), it walks you through setting one up in three steps. It looks for NUT servers on your network and lists them with their UPSes as they answer, or you type the address; then the optional login and the UPS; then when to shut down and whether to start with Windows. Synology's allow list and user, Synology's and Asustor's UPS names, and UniFi's login are explained where they matter.
- **Demo mode:** `WinNUT-ng.exe --demo`, or the link in the setup, shows WinNUT-ng with a simulated UPS that loses power every few minutes, so you can see the countdown without a NUT server. It never shuts the computer down, and keeps nothing.
- **Settings for many computers:** `WinNUT-ng.exe --import file` imports a settings export without opening a window. With `--machine`, an administrator sets the computer's settings: the service's, or without the service the ones each new user starts from. The MSI does the same with `SETTINGSFILE` (and `SETTINGSPASSPHRASE` for the passwords).

## [3.2.0] - 2026-12-04

WinNUT-ng now updates itself, and speaks 25 languages, with right-to-left layout for Arabic and Hebrew. 3.1.0 had release candidates but no stable release, so 3.2.0 brings both. It is the same as 3.2.0-rc.3; the details are in the release candidate entries below.

- **Update now**, in the banner and in About, downloads the new version, checks it against the SHA-256 checksum GitHub publishes, and installs it: the MSI upgrades in place and keeps the service, a portable copy replaces its exe, and Scoop or Chocolatey get their command. Never while a UPS is on battery or out of touch or a shutdown is pending.
- **Automatic updates in service mode**, at an hour an administrator picks, off by default.
- The update check runs **every day** while WinNUT-ng runs.
- **18 more languages**, machine translations like the first six, marked "not reviewed yet" until a native speaker has gone through them. Arabic and Hebrew are laid out right to left.
- Regional variants of a language (Austrian German, Canadian French, Hong Kong Chinese and so on) get that language instead of English, and fixes to layout in long languages, dark mode and the outage history.

## [3.2.0-rc.3] - 2026-12-04

No changes from rc.2. It gives rc.2's automatic install in service mode a newer version to install.

## [3.2.0-rc.2] - 2026-12-04

### Added
- **About** shows a newer version with **Update now**, even after the banner was dismissed, and otherwise has **Check for updates**. It shows the download's progress like the banner.

## [3.2.0-rc.1] - 2026-12-04

### Added
- **Update now:** when a newer release is out, the banner offers to install it. WinNUT-ng downloads the MSI or the portable zip for this computer, checks it against the SHA-256 checksum GitHub publishes, and installs it: the MSI upgrades in place and keeps the service, and a portable copy replaces its exe and restarts. A copy installed with Scoop or Chocolatey shows the command that updates it instead. Updates wait while a UPS is on battery or has lost its connection, or a shutdown countdown is running.
- **Automatic updates in service mode:** the service can install new versions by itself, every day at an hour an administrator picks, unless a UPS is on battery or out of touch or a shutdown is pending. It closes WinNUT-ng in every session while the new version installs, and starts it again afterwards.

### Changed
- The update check runs every day while WinNUT-ng runs, not only when it starts. The setting is now **Check for new versions every day**.

## [3.1.0-rc.3] - 2026-12-04

### Fixed
- French: in rc.1 and rc.2, 46 messages had lost a punctuation mark (a colon, semicolon, question mark, exclamation mark or closing quote) after a non-breaking space, and showed an invisible character in its place. They are complete again.

## [3.1.0-rc.2] - 2026-12-04

### Fixed
- At the outage history's smallest width, the start, end and UPS columns were squeezed to a few letters and the outcome to almost nothing. The columns now keep a readable width, and the table scrolls sideways.

## [3.1.0-rc.1] - 2026-12-04

### Added
- 18 more languages: Arabic, Czech, Danish, Dutch, Hebrew, Hungarian, Indonesian, Italian, Japanese, Korean, Norwegian (Bokmål), Polish, Portuguese (Brazil), Spanish, Swedish, Thai, Turkish and Vietnamese, for 25 in all. Like the first six, they are machine translations; **Settings → General** marks a language as not reviewed yet until a native speaker has gone through it.
- Arabic and Hebrew read right to left: windows, menus, tooltips and message boxes are mirrored. The gauges stay left to right, and so does text that isn't translated: host names, addresses, paths and certificate hashes, in fields and inside sentences, and the UPS's details, variables and dates.

### Fixed
- Windows set to a country's variant of a language that WinNUT-ng has, such as Austrian or Swiss German, Canadian French or Hong Kong Chinese, showed WinNUT-ng in English. The translations now cover every variant of their language. A language chosen in **Settings → General** is kept.
- Text was laid out as if it were American English whatever the language, so Chinese could be shown with Japanese glyph shapes, and numbers in some fields used English formats. WinNUT-ng now tells Windows which language its text is in.
- In dark mode, the rows of the outage history were white with white text, so they couldn't be read.
- On the dashboard, a gauge's name could run into the values at the ends of its scale in languages with longer words. The name now has a line of its own.
- In the outage history, the headers of the lowest charge and runtime columns were cut off in languages with longer words. The columns now widen to fit.
- In **Settings**, the labels of check boxes were cut off when the window was narrow. They now wrap.
- On the dashboard, long labels in the UPS's details (such as manufacturer and firmware) left little room for the values. The labels now wrap.
- In the outage history, a long outcome was cut off. It now ends in "…", and the whole text shows when you point at it.
- At the main window's smallest width, a long status such as Russian "low battery" ran under the buttons next to it. It now ends in "…", and the whole text shows when you point at it.

### Changed
- The test mode and "shutting down now" messages in the list of recent events are now whole sentences in every language, instead of a sentence with the action's name put in. The variable count reads "Variables: 26".

## [3.0.0] - 2026-12-04

First stable release of WinNUT-ng, a rewrite of [WinNUT-Client](https://github.com/nutdotnet/WinNUT-Client) 2.x in C# on .NET 10. It is the same as 3.0.0-rc.4; what changed since WinNUT-Client 2.x is in the prerelease entries below.

## [3.0.0-rc.4] - 2026-12-04

### Fixed
- With **Sleep** or **Hibernate** as the action, on a computer that can't do it (hibernation turned off, which is common, or no sleep state, as on many servers and virtual machines), nothing happened when the time came: WinNUT-ng reported the failure and the computer ran on battery until the UPS cut power. The same happened if Windows refused at that moment. WinNUT-ng now shuts the computer down instead, and says so. **Settings** warns when the chosen action isn't available on this computer, and the countdown window names what will actually happen. Test mode reports the shutdown it would fall back to.

### Changed
- The service pipe protocol is now version 5, for the shutdown in place of sleep or hibernate. As before, the app and the service must be the same version; the MSI upgrades both.

## [3.0.0-rc.3] - 2026-12-04

### Fixed
- With **Sleep** or **Hibernate** as the action, a computer woken while the UPS was still low (or still on battery past your limits) was no longer protected: the countdown that had sent it to sleep counted as still running, so no new one could start until mains power returned. Waking now ends that countdown, and the next readings start a new one if it is still needed. The same goes for a shutdown that failed, or one test mode only pretended to do.
- A countdown that was running when the computer went to sleep paused, as Windows timers do, but the countdown window counted on: after waking it showed 0:00 while time was still left, and **Postpone** could shut down at once. The countdown now pauses everywhere and goes on with the time it had left, but at least 30 seconds after waking, so a UPS that is back on mains can call it off first. A countdown for an FSD gets no extra time: mains power doesn't call it off.
- In tray mode, a computer woken with nobody at it (by a wake timer, Wake-on-LAN or Windows maintenance) wasn't monitored until someone used the mouse or keyboard: Windows reports such a wake differently, and WinNUT-ng only listened for the other kind. The service, for its part, could handle sleep and wake out of order, and so stay stopped after waking. Both now follow every sleep and wake, in order, and the computer goes to sleep only after the monitors have stopped.
- If the computer slept and woke while the pre-shutdown programs ran, the power action still ran when they finished, even with mains power back. It is now called off; the readings after waking decide. Without sleep, a countdown that has run out still goes ahead if power returns while the programs run, as before.

### Changed
- The service pipe protocol is now version 4, for the countdown that ends on waking. As before, the app and the service must be the same version; the MSI upgrades both.

## [3.0.0-rc.2] - 2026-12-03

### Changed
- The installer names "WinNUT-ng contributors" as the publisher in Installed apps, instead of NUTDotNet: WinNUT-ng is an independent project. Upgrades are unaffected.

### Fixed
- When the first reading on battery already reached a limit (the UPS went straight to low battery, say), the countdown was announced before the power failure. The outage history then didn't record that a countdown ran or why, "on battery" actions ran after "shutdown starting" ones, and the Activity list showed the countdown first. The decision is still made first; it is now announced after the reading's own events.
- **Several UPSes → Shut down when no UPS can carry this computer any longer** (new in rc.1):
  - **Cancel could be undone.** A UPS that ran low after the countdown started wasn't named in it, so after Cancel it started a new countdown, which then shut the computer down. Cancel now covers every UPS that is down by limits the user may cancel.
  - **Waking from sleep could shut down too soon.** The 30-second wait for a UPS that hasn't answered yet counted from when the computer went to sleep, not from when it woke. A low UPS that answered first after resume started the countdown at once, or with **Act immediately, without a countdown**, shut down while the other UPS could still carry the computer. Each UPS now gets a fresh wait whenever its monitoring starts. What a UPS reported before sleep, a settings change or a Disconnect no longer counts.
  - After a settings change, a UPS that was removed or no longer powers this computer could briefly come back into the decision.
- A UPS that reported stale data (DATA-STALE) for a while was compared with that stale reading once fresh data came back. Still on battery, it went "on battery" again: a second notification, and "on battery" actions ran again. Back on mains during the stale spell, "Power restored" was never reported and its actions never ran.
- In service mode, every restart of the service, including the one during an upgrade, showed "Can't reach the WinNUT-ng service. Start it in Services" at once. The app now waits 15 seconds for the service to come back before saying so.

## [3.0.0-rc.1] - 2026-12-03

### Added
- Shutdown limits per UPS. The limits on the Shutdown page are now the defaults, and a UPS that powers this computer can have its own on the UPSes page: charge, runtime, time on battery, the low-battery flag, FSD, estimated values and the server-lost fail-safe. Settings files from earlier versions keep their limits as the defaults.
- Redundant power supplies (upstream #90). **Shutdown → Several UPSes** can shut down only when no UPS that powers this computer can carry it any longer: at least one has reached its limits and the others have too, or can't be reached for 30 seconds. An FSD then counts only for its own UPS. The countdown names every UPS that is down, and is cancelled as soon as one can carry the computer again. The default stays: any UPS that reaches its limits starts a shutdown.
- Rated power and battery values per UPS (upstream #69, PR #241, #136). On the UPSes page you can enter a UPS's rated watts, rated VA, power factor, and battery voltages when empty and full. Your rated values replace the UPS's own in the watts estimate; measured watts still come first. Your voltages are used for the charge estimate and the battery voltage gauge.
- Settings export and import (upstream #121). **Settings → General → Export settings…** saves everything in the window to a `.winnut-ng.json` file, and **Import settings…** loads one into the window for review before saving. Passwords, webhook URLs and headers and email passwords are left out unless you choose to include them, encrypted with a passphrase of at least 8 characters (AES-256-GCM, key from PBKDF2-SHA256 at 600,000 iterations). In service mode the service encrypts the secrets it keeps; exporting needs administrator rights like the other service settings.

### Fixed
- A password saved by another Windows user or on another computer (a copied `settings.json`, upstream #224) failed quietly: WinNUT-ng logged in without it and showed the server's ACCESS-DENIED. Now it doesn't try, says the password must be entered again, and keeps monitoring. The settings page shows the same warning under the password, and under a webhook URL, webhook headers or email password that can't be read. In service mode the service marks such a secret as unreadable instead of stored, and keeps it until it is replaced.

### Changed
- When a UPS reports no charge but reports `battery.voltage.low` and `battery.voltage.high`, the charge is now estimated between those, instead of from a guess of 12 V blocks.
- The service pipe protocol is now version 3: a countdown carries every UPS behind it, and the `exportSecrets` request encrypts the service's secrets for a settings export. The app and the service must be the same version.

## [3.0.0-beta.2] - 2026-12-02

### Added
- Event actions (upstream #92, #68, discussion #236). **Settings → Actions** runs a program, calls a webhook or sends an email when a UPS goes on battery, comes back on mains, runs low, needs a new battery, is overloaded, gets an FSD, loses or regains its connection, or when a shutdown countdown starts or is cancelled:
  - Each action can be limited to some UPSes and can wait first, and is called off if the condition clears in the meantime.
  - **Just before shutting down** is a pre-shutdown command, like PowerChute's command file. With **Wait for it to finish**, the shutdown waits for the program, up to its time limit (at most 10 minutes), and the countdown window says so.
  - Programs (including `.bat`, `.cmd` and `.ps1`) run without a window and get the event in `WINNUTNG_*` environment variables. In service mode they run as SYSTEM, and the service refuses a program or script that anyone but administrators can change.
  - Webhooks have presets for ntfy, Discord, Slack, Home Assistant, Gotify and plain JSON, placeholders such as `{ups}` and `{message}` (JSON-escaped in a JSON body), and 3 tries. The URL and headers are stored encrypted.
  - Email goes through port 587 with STARTTLS or a relay on port 25; port 465 isn't supported. The password is stored encrypted.
  - **Test** runs an action now with a test event, before saving. In test mode, programs only run if you allow it; webhooks and emails run by default.
  - A failed action is reported in Activity and the log, and never holds up a shutdown.
- Outage history. Every time a UPS runs on battery, WinNUT-ng records when the outage started and ended, the lowest charge and runtime, any shutdown countdown, and what happened to the computer:
  - **⋯ → Outage history** lists the outages with filters by UPS and length, and totals for the last 30 days and 12 months.
  - **Export…** saves them as CSV.
  - The history is kept for 5 years in `history.jsonl` in the data folder (the service's, in service mode). An outage cut short by a shutdown or crash is finished at the next start.

### Changed
- A copy started with its own `WINNUTNG_HOME` folder runs beside the normal one instead of handing over to it.
- The service pipe protocol gains the `event`, `action`, `history` and `testAction` messages, and settings carry the actions, with their secrets shown only as stored.

## [3.0.0-beta.1] - 2026-12-02

### Added
- Windows service mode (upstream #46). The same exe runs as the service with `--service`:
  - It monitors, decides and carries out the power action for the whole computer, with settings in `%ProgramData%\WinNUT-ng` (Administrators and SYSTEM only) and the password encrypted for the machine.
  - When the service is installed, the app in each session connects to it over a named pipe and shows its data and countdown.
  - Any local user can postpone, or cancel their own limits. Changing settings opens an elevated settings window.
- The MSI has a setup wizard. On its **Custom Setup** page, **Windows service** (off by default, or `SERVICE=1` on the msiexec command line) installs the service:
  - It runs from `WinNUT-ng.Service.exe` as LocalSystem, with automatic delayed start, after TCP/IP, and restarts after a failure.
  - The app starts at logon for every user.
- [RESEARCH.md](RESEARCH.md): the findings behind PLAN.md and ROADMAP.md, in one place.

### Changed
- A new icon of its own, a hex nut with a lightning bolt, replaces the icon taken over from WinNUT-Client. `tools/make_icon.py` draws it.

### Fixed
- Upgrading while the app is running no longer needs a reboot. The installer used to ask the app to close as if its window was closed, which only hides it to the tray. Now the app exits, saves its settings and is started again in the tray once the upgrade is done.
- Screen readers announce the UPS names in the UPS picker, instead of a class name.

## [3.0.0-alpha.4] - 2026-12-02

### Added
- [ROADMAP.md](ROADMAP.md), a short release-by-release plan.

### Fixed
- A reply line or list from the server no longer has unbounded size. A line over 8,192 characters, or a list of more than 10,000 items, drops the connection as a protocol error, so a broken or hostile server can't make the app use unbounded memory.
- Closing a connection while a command was still running could fail inside the command lock. The running command, and any waiting for their turn, now fail at once with a "connection was closed" error.
- A command that waits more than the command timeout for earlier ones to finish now times out, without marking the connection broken. Before, the wait had no limit.

## [3.0.0-alpha.3] - 2026-12-02

### Security
- A pinned server certificate is now enforced. Before, a different certificate was still accepted if a trusted certificate authority had signed it, or if "allow untrusted certificates" was on. Now only the pinned certificate is accepted. "Test connection" can still read a changed certificate so you can trust it again.

### Added
- A **time on battery** limit: shut down after the UPS has been on battery for a set number of minutes. This is the dependable trigger for UPSes that don't report runtime.
- **If the server is lost**, an optional fail-safe like upsmon's `DEADTIME`, off by default. If the UPS was on battery when its server stopped answering, or its data went stale, a countdown starts after the time you set. It is cancelled if the server answers again.
- A **Cancel** button in the countdown for the limits you set yourself (charge, runtime, time on battery, server lost). After a cancel, those limits stay quiet for that UPS until mains power returns. The low-battery flag and FSD still apply and can't be cancelled; if either arrives during a countdown, the Cancel button goes away.
- An **Also act on charge and runtime that WinNUT-ng estimated** option, off by default.
- Settings from WinNUT-Client 2.2 and older, which were kept in the registry, are imported on first run, like the 2.3 `user.config`.
- The README explains how to get past the Windows SmartScreen warning (releases aren't code-signed) and how to check a download against the SHA-256 hash in the release notes.

### Changed
- A limit of 0 now turns that limit off. Before, a UPS reporting 0 % or 0 s while on battery triggered a shutdown at once.
- Charge and runtime that WinNUT-ng estimated from battery voltage no longer trigger a shutdown unless you turn the new option on.
- A forced shutdown (FSD) countdown is cancelled if the server clears the flag while the UPS is on mains. Mains power alone still doesn't cancel it.
- Errors point at the fix. ACCESS-DENIED mentions Synology's "Permitted DiskStation Devices" list, and an unknown UPS name mentions Discover and Synology's `ups` name.
- **Discover** and **Test connection** log in first when a username is set, since some servers (the UniFi UPS Tower) only list their UPSes to a logged-in user. A list that never ends now says to enter credentials.
- The "Start with Windows" entry is rewritten on every start, so it follows the app if it moves.

### Fixed
- An FSD flag that was already set, with the UPS on mains, when WinNUT-ng started was acted on. A flag left over from an earlier event could shut the PC down every time it started. It is now ignored unless the UPS goes on battery or the flag appears while WinNUT-ng is watching.
- A failed login was shown only until the first successful poll. The warning now stays.
- An error in one event handler was treated as a lost connection and forced a reconnect.
- After sleep or a clock change without a resume event from Windows, the old connection was kept. A poll that comes back much later than planned now reconnects at once, without a "connection lost" notification.
- A brief DATA-STALE from the driver is retried for up to two seconds before the data is marked stale.
- **Cancel** in Settings, and the Esc key, did nothing.
- Copy in the Variables window showed the error report when another program held the clipboard, which is common over Remote Desktop. It now says the clipboard is busy. Export likewise gives a plain message for a file it can't write.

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

[Unreleased]: https://github.com/dmang-dev/winnut-ng/compare/v3.11.1...HEAD
[3.11.1]: https://github.com/dmang-dev/winnut-ng/compare/v3.11.0...v3.11.1
[3.11.0]: https://github.com/dmang-dev/winnut-ng/compare/v3.10.0...v3.11.0
[3.10.0]: https://github.com/dmang-dev/winnut-ng/compare/v3.9.0...v3.10.0
[3.10.0-rc.4]: https://github.com/dmang-dev/winnut-ng/compare/v3.10.0-rc.3...v3.10.0-rc.4
[3.10.0-rc.3]: https://github.com/dmang-dev/winnut-ng/compare/v3.10.0-rc.2...v3.10.0-rc.3
[3.10.0-rc.2]: https://github.com/dmang-dev/winnut-ng/compare/v3.10.0-rc.1...v3.10.0-rc.2
[3.10.0-rc.1]: https://github.com/dmang-dev/winnut-ng/compare/v3.9.0...v3.10.0-rc.1
[3.9.0]: https://github.com/dmang-dev/winnut-ng/compare/v3.8.0...v3.9.0
[3.9.0-rc.1]: https://github.com/dmang-dev/winnut-ng/compare/v3.7.0-rc.1...v3.9.0-rc.1
[3.8.0]: https://github.com/dmang-dev/winnut-ng/compare/v3.7.0...v3.8.0
[3.8.0-rc.1]: https://github.com/dmang-dev/winnut-ng/compare/v3.7.0...v3.8.0-rc.1
[3.7.0]: https://github.com/dmang-dev/winnut-ng/compare/v3.6.0...v3.7.0
[3.7.0-rc.1]: https://github.com/dmang-dev/winnut-ng/compare/v3.6.0...v3.7.0-rc.1
[3.6.0]: https://github.com/dmang-dev/winnut-ng/compare/v3.5.0...v3.6.0
[3.6.0-rc.1]: https://github.com/dmang-dev/winnut-ng/compare/v3.5.0...v3.6.0-rc.1
[3.5.0]: https://github.com/dmang-dev/winnut-ng/compare/v3.4.0...v3.5.0
[3.5.0-rc.1]: https://github.com/dmang-dev/winnut-ng/compare/v3.4.0...v3.5.0-rc.1
[3.4.0]: https://github.com/dmang-dev/winnut-ng/compare/v3.2.0...v3.4.0
[3.4.0-rc.1]: https://github.com/dmang-dev/winnut-ng/compare/v3.3.0-rc.1...v3.4.0-rc.1
[3.3.0-rc.1]: https://github.com/dmang-dev/winnut-ng/compare/v3.2.0...v3.3.0-rc.1
[3.2.0]: https://github.com/dmang-dev/winnut-ng/compare/v3.0.0...v3.2.0
[3.2.0-rc.3]: https://github.com/dmang-dev/winnut-ng/compare/v3.2.0-rc.2...v3.2.0-rc.3
[3.2.0-rc.2]: https://github.com/dmang-dev/winnut-ng/compare/v3.2.0-rc.1...v3.2.0-rc.2
[3.2.0-rc.1]: https://github.com/dmang-dev/winnut-ng/compare/v3.1.0-rc.3...v3.2.0-rc.1
[3.1.0-rc.3]: https://github.com/dmang-dev/winnut-ng/compare/v3.1.0-rc.2...v3.1.0-rc.3
[3.1.0-rc.2]: https://github.com/dmang-dev/winnut-ng/compare/v3.1.0-rc.1...v3.1.0-rc.2
[3.1.0-rc.1]: https://github.com/dmang-dev/winnut-ng/compare/v3.0.0...v3.1.0-rc.1
[3.0.0]: https://github.com/dmang-dev/winnut-ng/compare/v3.0.0-rc.4...v3.0.0
[3.0.0-rc.4]: https://github.com/dmang-dev/winnut-ng/compare/v3.0.0-rc.3...v3.0.0-rc.4
[3.0.0-rc.3]: https://github.com/dmang-dev/winnut-ng/compare/v3.0.0-rc.2...v3.0.0-rc.3
[3.0.0-rc.2]: https://github.com/dmang-dev/winnut-ng/compare/v3.0.0-rc.1...v3.0.0-rc.2
[3.0.0-rc.1]: https://github.com/dmang-dev/winnut-ng/compare/v3.0.0-beta.2...v3.0.0-rc.1
[3.0.0-beta.2]: https://github.com/dmang-dev/winnut-ng/compare/v3.0.0-beta.1...v3.0.0-beta.2
[3.0.0-beta.1]: https://github.com/dmang-dev/winnut-ng/compare/v3.0.0-alpha.4...v3.0.0-beta.1
[3.0.0-alpha.4]: https://github.com/dmang-dev/winnut-ng/compare/v3.0.0-alpha.3...v3.0.0-alpha.4
[3.0.0-alpha.3]: https://github.com/dmang-dev/winnut-ng/compare/v3.0.0-alpha.2...v3.0.0-alpha.3
[3.0.0-alpha.2]: https://github.com/dmang-dev/winnut-ng/compare/v3.0.0-alpha.1...v3.0.0-alpha.2
[3.0.0-alpha.1]: https://github.com/dmang-dev/winnut-ng/releases/tag/v3.0.0-alpha.1
