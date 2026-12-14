# Roadmap

Where WinNUT-ng is going, release by release. The research behind it (upstream issues, other Windows NUT clients, known problems) is in [PLAN.md](PLAN.md); what has shipped is in [CHANGELOG.md](CHANGELOG.md).

| Release | Theme | Status |
|---|---|---|
| 3.0.0-alpha.3 | Make shutdown decisions trustworthy | Released |
| 3.0.0-alpha.4 | Harden the NUT client | Released |
| 3.0.0-beta.1 | Windows service mode | Released |
| 3.0.0-beta.2 | Event actions and outage history | Released |
| 3.0.0-rc.1 | Per-UPS power policy | Released |
| 3.0.0-rc.2 | Fixes after rc.1 | Released |
| 3.0.0-rc.3 | Sleep and wake | Released |
| 3.0.0-rc.4 | Shut down when sleep or hibernate isn't possible | Released |
| 3.0.0 | Stable release, the same as rc.4 | Released |
| 3.1.0 | 25 languages, with right-to-left layout | Released in 3.2.0 |
| 3.2.0 | Updates from inside the app | Released |
| 3.3.0 | Easier setup and deployment | Released in 3.4.0 |
| 3.4.0 | UPS control | Released |
| 3.5.0 | History chart and event log | Released |
| 3.6.0 | MQTT, Prometheus and the protocol library | Released |
| 3.7.0 | Power policy for complex setups | Released |
| 3.8.0 | Battery health and energy use | Released |
| 3.9.0 | Coming back after an outage | Released |
| 3.10.0 | Other machines, VMs and more ways to be told | Released |
| 3.11.0 | Trusted updates and fewer false alarms | Released |
| 3.11.1 | The first signed update, seen working | Released |
| After 3.7.0 | Real-world tests and what else is open | Planned |

## 3.0.0-alpha.3: make shutdown decisions trustworthy (released)

The tool must never shut down when it shouldn't, and always shut down when it should.

- Ignore an FSD flag that is left over from an earlier event. Honour "follow FSD" strictly.
- A limit of 0 means "off". Estimated charge and runtime count only when the user opts in.
- **Shut down after N minutes on battery**, the dependable trigger for UPSes that report no runtime.
- **Fail-safe when the server is lost during an outage**, like upsmon's `DEADTIME`. Optional, off by default.
- A **Cancel** button in the countdown for the user's own limits.
- Errors that point at the fix (Synology allow list, Discover, credentials).
- Import 2.2 settings from the registry.
- Reconnect after a jump in wall-clock time; retry a brief DATA-STALE.

## 3.0.0-alpha.4: harden the NUT client (released)

The last known problems in PLAN.md (7, 8 and 12):

- Limit the length of a reply line and the size of a list, so a broken or hostile server can't use unbounded memory.
- Make disposing a connection safe while a command is still running.
- Let the command timeout cover waiting for the command lock.

## 3.0.0-beta.1: Windows service mode (released)

The biggest gap among Windows NUT clients and the most requested feature (upstream #46).

- `WinNutNg.Service` runs as LocalSystem and does the monitoring, the shutdown decisions and the power actions. The WPF app becomes a client for the UI, the countdown and settings.
- Settings are machine-wide in `%ProgramData%\WinNUT-ng\settings.json`, readable by Administrators and SYSTEM only. The password uses DPAPI `LocalMachine` scope.
- The app talks to the service over a named pipe with an ACL. Changing settings needs elevation; postponing a countdown doesn't.
- The service starts after the network is up and waits for valid data before deciding anything (see [nut#3286](https://github.com/networkupstools/nut/issues/3286)).
- The MSI offers "Install as a service". Without it, the per-user tray mode stays.
- With nobody logged in, the service acts on its own. With users logged in, every session's tray app shows the countdown.

## 3.0.0-beta.2: event actions and outage history (released)

Design (agreed): [docs/design-beta.2.md](docs/design-beta.2.md).

- **Event actions** (upstream #92, #68, discussion #236): run a program or script, call a webhook, or send an email on online, on battery, low battery, FSD, connection lost or restored, and shutdown starting. Each action can have a delay and can be cancelled if the condition clears. Actions honour test mode. A pre-shutdown command runs before the shutdown.
- **Outage history** (upstream #245): start, end, duration, lowest charge and runtime, and whether a shutdown happened, with CSV export. A chart can follow later.

## 3.0.0-rc.1: per-UPS power policy (released)

The design is in [docs/design-3.0.0.md](docs/design-3.0.0.md).

- Per-UPS limits for charge, runtime and time on battery, instead of one global set.
- Shut down when *any* UPS that powers this computer triggers, or only when none can carry it any longer, for PCs with redundant power supplies (upstream #90).
- Per-UPS overrides for nominal VA, nominal watts and power factor (upstream #69, PR #241), and battery voltage limits for charge estimates (upstream #136).
- A password that can't be decrypted, from another user or computer, is reported instead of failing quietly (upstream #224).
- Settings export and import, without the passwords or with them encrypted by a passphrase (upstream #121).
- Not in 3.0.0: named groups of UPSes, a per-UPS power action, command-line import.

## 3.0.0-rc.2: fixes after rc.1 (released)

- Fixes from the logs of a real upgrade, a review of the rc.1 changes, and drills:
  - A countdown that starts with the first reading on battery is announced after that reading's events, so the outage history records it.
  - No "start the service" warning while the service restarts, as it does during an upgrade.
  - "Only when no UPS can carry this computer": Cancel covers a UPS that went down during the countdown; each UPS gets a fresh 30-second wait after sleep; nothing is decided on data from before sleep or a settings change.
  - Stale data no longer repeats "on battery" or hides "power restored".
- Tested: two UPSes against the real service (`--service-console`) and app, in both modes, with scripted FakeUpsd drills. Not covered: real sleep and resume, which the tests cover only in the coordinator.

## 3.0.0-rc.3: sleep and wake (released)

- Fixes from a review of how sleep is handled, and two independent reviews of those fixes:
  - With Sleep or Hibernate as the action, a computer woken on battery is protected again: waking ends the countdown that sent it to sleep.
  - A countdown pauses while the computer sleeps, in the window and for Postpone as well as in the timer, and runs at least 30 seconds after waking (not for an FSD).
  - Sleep and wake come from `PowerRegisterSuspendResumeNotification` in both modes: in order, with sleep waiting for the monitors to stop, and including wakes with nobody at the computer.
  - A power action that sleep and waking overtook (while pre-shutdown programs ran) is called off.
- Tested: unit and engine tests for each case, including the Windows registration; `--service-console` runs with it. Not covered: a real sleep, as this development machine supports no sleep state.

## 3.0.0-rc.4: shut down when sleep or hibernate isn't possible (released)

- With Sleep or Hibernate as the action, a computer that can't do it, or where Windows refuses, shuts down instead of staying on battery until the UPS cuts power. Settings warns, and the countdown window names the action that will happen.
- Tested: engine tests for an unavailable action, a refused one and test mode; the capability check on this development machine (shutdown only); the Settings warning rendered off-screen. Not covered: the capability check on a computer that can sleep.

## 3.0.0: stable release (released)

- The same as rc.4, with the version changed. The real sleep test moved to [after 3.7.0](#after-370-real-world-tests-and-what-else-is-open).
- After the release: commit `bucket/winnut-ng.json` (Scoop) and push the Chocolatey package. Submit to WinGet once the project is old enough (see Distribution).

From 3.1 on, each minor release gets one `-rc.1` on GitHub first. Package managers get the stable releases only.

## 3.1.0: 25 languages, with right-to-left layout (released in 3.2.0)

3.1.0 had three release candidates but no stable release: its languages shipped in 3.2.0.

WinNUT-ng ships 7 languages, as do upstream and Coco.Nut. The most among the other Windows clients is 22 (Electron Easy UPS Client); Synology DSM has 21. 3.1 goes to 25.

**Groundwork** (from [PLAN.md, Translations](PLAN.md#translations)):

- Done: **neutral culture names:** rename `de-DE` to `de`, `fr-FR` to `fr`, and so on (`zh-Hans` and `zh-Hant` for Chinese), so Windows set to de-AT, fr-CA or zh-HK no longer falls back to English. Map the old names in existing settings.
- Done: **WPF `Language` follows the UI culture**, so Japanese, Korean and Chinese get the right glyphs.
- Done: **whole sentences only:** one string per action instead of inserting a translated action name (`Event_Executing`, `Event_TestModeExecuted`), and count strings without plurals (`Variables_Count`). Polish, Czech and Arabic have up to six plural forms.
- Done: **pseudo-localization** (+40 % length, accented characters; `"language": "qps-ploc"` in a Debug build) and fixes for what it found: gauge names ran into the scale values, and two History headers were cut off. The Settings list (240 px), the dashboard's left column (300 px), the Variables columns and the countdown window (520 px) held. Checked again with all 25 languages, in every window and at each window's smallest width: check box labels and the dashboard's device labels now wrap, and a long status or History outcome ends in "…" with a tooltip.
- Done: **translator context:** a comment for each string that has placeholders or could be read two ways, in `Translations/context.json`.
- Done: **the JSON files are what the app reads** (embedded, no generated `.resx`), so a change on Weblate needs no build step; `TranslationTests` checks keys and placeholders. `Loc.AvailableLanguages` comes from the files.
- **Hosted Weblate** (Libre plan), with `strings.en.json` as the source. Done: the project [winnut-ng](https://hosted.weblate.org/projects/winnut-ng/), on a Libre trial that Weblate extended by three months in December 2026, connected through the Weblate GitHub app (which brings its own webhook and opens pull requests), and the component `winnut-ng` with all 25 languages (432 strings each) and the 79 translator comments (`tools/weblate_context.py`). Weblate's approval moved to [after 3.7.0](#after-370-real-world-tests-and-what-else-is-open): the Libre plan asks for three months of active development, which WinNUT-ng reaches about 2027-03-02, and Weblate re-evaluates the project in early March.

**Right-to-left layout**, for Arabic and Hebrew:

- Done: `FlowDirection` for every window, context menu and tooltip from the language (`Loc.ApplyDirection`); message boxes with `RtlReading` (`Dialog.Show`).
- Done: the gauges stay left-to-right (the tray icon is drawn with GDI and isn't mirrored; there are no charts). So do the UPS's details on the dashboard, the Variables columns, the History dates and UPS names, and the times in recent events (`LeftToRightCell`).
- Done: host names, addresses, UPS names and certificate hashes stay left-to-right inside sentences (`Loc.Format` puts left-to-right marks around values; WPF ignores embeddings and isolates), and in the fields where they are typed. WPF's `Language` isn't set for Arabic: with it, WPF lays out "SHA-256" as "256-SHA" and moves the digits of an address, whatever marks the text has.
- Done: Western digits, as Windows uses by default for Arabic.

**Languages:**

| | Languages |
|---|---|
| Today (7) | en, de, fr, ru, uk, zh-Hans, zh-Hant |
| New (18), drafted | es, pt-BR, it, pl, ja, ko, cs, tr, nl, hu, sv, da, nb, th, vi, id, ar, he |

The new ones cover Synology DSM's 21 languages (except pt-PT) plus Arabic, which has a volunteer (upstream #246), and the most-used languages in the [Steam survey](https://store.steampowered.com/hwsurvey/). They start as machine drafts, as the first six did, and the language picker marks a language "not reviewed yet" until a native speaker has gone through it on Weblate. Review order: German first (users criticised the 2.x translation), then es, pt-BR, ja and ar, whose communities asked or offered.

## 3.2.0: updates from inside the app (released)

Today WinNUT-ng only says that a new release exists; users then download it from GitHub. UPS-Hub and WinNutCPlus update themselves.

- **Check every day** while the app runs, not only at start-up (upstream #175).
- **Update with one click** from the notification or About: download the right file for this computer (x64 or ARM64; MSI or portable), check its SHA-256 against the one GitHub publishes for the release, and install it.
  - **MSI:** run the installer with a progress bar. It asks for elevation, as settings do, and keeps the service if it was installed.
  - **Portable:** swap the files next to the exe and restart.
  - **Scoop and Chocolatey:** say which command updates it (`scoop update winnut-ng`, `choco upgrade winnut-ng`) instead, so the package manager doesn't lose track of the version. WinGet recognises MSI updates, so it can use the MSI path.
- **Optional: install automatically** (service mode), at a set time, for unattended machines.
- **Never during an outage:** not while any UPS is on battery, a countdown is running or the connection is lost.
- **Channel:** stable only, or prereleases too, as the update check offers today.
- **Without code signing**, the SHA-256 check protects against a broken or swapped download, but not against someone who takes over the GitHub account. Say so in the docs.

Done:
- The daily check, and **Update now** in the banner: picks the release file for the kind of install and the architecture, refuses a file without a published SHA-256 or one that doesn't match, and installs it. Portable tested end to end (a build labelled rc.2 updated itself to rc.3 from GitHub, and the next start removed the old exe and the download). Scoop and Chocolatey get their command, copied to the clipboard. Nothing happens while a UPS is on battery or reconnecting, or a countdown runs. The README's **Updating** section explains what the checksum does and doesn't protect against.
- Automatic install in service mode, at an hour an administrator picks: the service checks, downloads into its locked-down data folder, holds back during an outage (retrying for two hours), asks the apps in every session to close (ending any that don't within a minute), runs the MSI silently, and the new service starts the apps again in those sessions as their users. Windows Installer can't close apps in other sessions itself. Tested: the window rule, the setting's round trip and the notice to apps, and the new service finishing a pending update; not yet a real install.
- The new strings in all 24 languages (machine translations, like the rest until reviewed).
- **Update now** and **Check for updates** in About. Tested end to end: a portable copy labelled 3.1.0-rc.2 updated itself from About to the published 3.2.0-rc.1, which then removed the old exe and the download.
- **Update now** with the MSI, tested on a real install with the service: 3.2.0-rc.1 updated itself to rc.2 from the banner. Windows asked for permission, the app closed and started again, the service was upgraded and kept running, and the download was removed.

Released without a real test of the service's automatic install, which moved to [after 3.7.0](#after-370-real-world-tests-and-what-else-is-open).

## 3.3.0: easier setup and deployment (released in 3.4.0)

New users arriving from WinGet, Scoop and Chocolatey meet the setup problems that fill the upstream tracker (#79–#83, #96, #73, #194, #239, discussion #213).

- **LAN discovery of NUT servers:** probe port 3493 on the local subnets, then `LIST UPS` on each server found. UPS-Hub has it.
- **First-run wizard:** server (found or typed), login, UPS, then the shutdown limits, with the known fixes (Synology allow list and `ups` name, Asustor's `asustor`, UniFi login) at the step where they bite.
- **Demo mode** (`--demo`): a simulated UPS that goes on battery, so people can try WinNUT-ng, and the countdown, without a server. It also helps screenshots and testing.
- **Command-line import for deployment:** `WinNUT-ng.exe --import settings.json` and an MSI property (`SETTINGSFILE=...`) that imports on install, using the 3.0.0 export format.

Done:
- **Demo mode:** a small upsd inside the app, on 127.0.0.1, serving a UPS that loses power every four minutes and drains to the default limit in 40 seconds. The demo's data lives in `%TEMP%\WinNUT-ng-demo`, empty at each start; it runs beside the real app, never uses the service, and always only simulates the power action. Tried: the countdown, the low-battery flag, the simulated shutdown and the power coming back.
- **Import from the command line:** `--import` for the user (tray mode), `--machine` for the computer (the service's settings, or the start for new users), with the passphrase from a file, the command line or `WINNUTNG_PASSPHRASE`; exit codes for scripts. The MSI's `SETTINGSFILE` and `SETTINGSPASSPHRASE` run it as SYSTEM between registering and starting the service, without logging the passphrase. Tried: the messages and exit codes, and the MSI's tables. Not tried: `--machine` and the MSI import themselves, which need an elevated install.
- **LAN discovery:** this computer, the gateways and DNS servers, then each local subnet (whole up to /20), 256 at a time; version and UPSes for each server, and whether it refuses this computer or wants a login first. Tried on this development machine, a Hyper-V guest on a /20 whose server is the host: found in seconds.
- **First-run setup:** server, login and UPS, then the limits, action, countdown and start with Windows. Tried end to end against a real upsd 2.8.5.

- **Translations** of the new strings into all 24 languages. The Synology menu names in the other languages are best guesses, since DSM's own translations weren't at hand.

## 3.4.0: UPS control (released)

The protocol library already supports both; this adds the UI. The Rust client has INSTCMD.

- **Instant commands:** a panel per UPS with what `LIST CMD` offers, the common ones first (battery test quick and deep, beeper on, off and mute, calibration), and the result of each. Commands like `load.off` and `shutdown.*` need a second confirmation.
- **Writable variables:** edit what `LIST RW` offers (for example `battery.charge.low`, `ups.delay.shutdown`, `input.transfer.*`) from the Variables window, with the type and range NUT reports.
- **Clear errors for the server's permissions:** `instcmds` and `actions = SET` in `upsd.users` are separate from monitoring, so say which one is missing.
- **Service mode:** commands go through the service and need elevation, like settings.
- **A scheduled battery test** (monthly, say), which commercial tools offer.

Done:
- **Protocol:** `GET TYPE`, `LIST ENUM`, `LIST RANGE`, and `SET TRACKING` with `GET TRACKING` (NUT 2.8.0+), so a command's result comes from the driver, not just upsd. Older servers, or a tracking request upsd refuses, fall back to "sent". The fake server in the tests does all of it.
- **Commands window:** the common commands first, with chips for the ones that cut the power or run the battery down; those ask first, with No as the default. A delay box for commands that take one. Each run opens its own connection with the UPS's login or one typed in, kept in memory until the app closes.
- **Permissions:** upsd answers `ACCESS-DENIED` both for a wrong password and for a user without the permission, so the login prompt names the `upsd.users` line the command needs (`instcmds = …` or `actions = SET`) and asks again.
- **Changing values:** a pencil on the writable rows of Variables. Choices from `LIST ENUM`, ranges from `LIST RANGE`, a maximum length for strings; the value is checked before it's sent.
- **Service mode:** listing is open to every local user. Running or changing with the service's stored login needs an administrator, while a typed login works for anyone, since the server checks it.
- **Scheduled battery test:** every 7, 14, 30 or 91 days at a chosen hour, only on mains with 90 % charge, no test or calibration running and no shutdown pending; a refused test is retried the next day. `ups.test.result` changes become an event, which actions can send.
- **Translations** of the new strings into all 24 languages.
- Tried in the app against FakeUpsd: the login prompt and a wrong password, a quick test and its result in Recent events, declining `load.off`, a choice and an out-of-range number in the edit dialog, and the setting.

## 3.5.0: history chart and event log (released)

The Rust and Electron clients have charts.

- **A chart** of charge, runtime, load and input voltage, per UPS, over the last day, week or month, with outages marked. Needs sampled storage beside the outage history, with a size limit.
- **An event log** that is kept across restarts, filterable, and exportable to CSV. Today the activity list lasts only until the app closes; the log file has the same events, mixed in with diagnostics.
- **The primary's time left** (upstream #244): an optional per-UPS setting "the server shuts down after N minutes on battery". The tray tooltip then shows both, such as "PC: 2:10, NAS: 3:40", and Settings warns when the PC's own limits would let the server go first.

Done:
- **Sampled storage:** the engine (the service, in service mode) writes a reading every 60 seconds on mains, every 10 seconds on battery and at once when the power changes, only from fresh readings of a connected UPS. One CSV file per UPS and UTC day, kept 35 days and trimmed to 100 MB. Reads average the samples into at most 1500 points, at least a minute apart, and count outages and time on battery from the raw samples.
- **Chart:** four panels sharing one time axis and one hover line, outages shaded, gaps (no readings for over 2.5 steps) left blank. Day, week and month; refreshed every minute.
- **Event log:** `events.jsonl` with UPS events, action results and power actions, kept a year and trimmed to 20 MB; cleared events and **Test** runs left out. Filter by UPS, period, type and text; CSV export. In service mode apps read it from the service, like the chart's samples; both are open to every local user.
- **The primary's time left:** the computer's time is the countdown under way, or the first limit it will reach (time on battery, runtime, or charge assuming it falls evenly over the runtime) plus the countdown. Settings warns when there is no time-on-battery limit or when that limit, the countdown and the postponement leave less than a minute before the server goes, and gives the longest limit that would do.
- **Translations** of the new strings into all 24 languages.
- Tried in the app with a seeded week (three outages and a gap) and against FakeUpsd: the chart, the hover, the filters, and both times left on battery.

## 3.6.0: MQTT, Prometheus and the protocol library (released)

What the Linux tools (Eneru, nutalert, nutwatch) offer, from the Windows side: the PC's own view, including its shutdown state, which the NUT server doesn't know.

- **MQTT:** publish each UPS's state, the main values and the PC's shutdown state (idle, counting down, shutting down) to a broker, with Home Assistant discovery so the sensors appear on their own. TLS and a login, the password kept like the NUT ones.
- **Prometheus:** an optional `/metrics` endpoint with the same values, on localhost only unless the user opens it to the network.
- **Both work in service mode**, so they keep reporting with nobody logged on. Both off by default.
- **The protocol library as a NuGet package:** `WinNutNg.Nut` under a neutral name, with a stable, semantically versioned API. See [PLAN.md, Relationship with upstream](PLAN.md#relationship-with-upstream-and-coconut). Whether to contact upstream and Coco.Nut first is still to decide.

Done:
- **MQTT:** a publish-only MQTT 3.1.1 client of our own (no new dependency): login, TLS (optionally accepting an untrusted certificate), keep-alive, and a retained last will on `…/status`. Retained JSON per UPS and for the computer; values throttled to an interval, while power, connection and shutdown changes go at once. Reconnects with backoff, logging a failure once. Home Assistant discovery by profile id, announced only for values the UPS reports; a renamed UPS's old topic and a removed UPS's entities are cleared.
- **Prometheus:** a small socket-based HTTP server (no URL reservation needed, the same for a user and the service), 127.0.0.1 and ::1 unless opened. nut_exporter's metric names, default port 9199 and its `/ups_metrics` path; serials, ids, dates and versions left out of the values. A port that's taken shows in Recent events (tray mode) or the log.
- **Service mode:** the service runs both; the MQTT password travels like the action secrets (masked, sent only when typed, encrypted for the machine) and is in settings exports only encrypted with the passphrase. Apps that don't know the section leave the service's alone.
- **Settings → Integrations**, with a test of the broker connection and where the topics and the endpoint are.
- **Translations** of the new strings into all 24 languages.
- Tried in the app against FakeUpsd's new broker: discovery, values, an outage and a low-battery countdown going out at once, the simulated action and back to idle, the last will when the app was killed, and the metrics endpoint.
- **NutSharp:** the protocol library is now `src/NutSharp` (namespace, assembly and package `NutSharp`), version 1.0.0 on its own, for .NET 8 and 10, with XML documentation for the whole public API, a package readme with examples, Source Link and a symbols package. CI packs it on every run (the `nutsharp` artifact). The readme's examples were compiled against the packed package for .NET 8 and run against FakeUpsd. A manual **Publish NutSharp** workflow tests, packs and pushes it, refusing a version that doesn't match the project file.

## 3.7.0: power policy for complex setups (released)

- **Named groups of UPSes:** "shut down when both A and B, or C, can no longer carry the PC".
- **A power action per UPS:** for example hibernate on one UPS and shut down on another.
- **Scheduled shutdown and restart** (PowerChute has it): like Task Scheduler, but with the countdown, Cancel and the pre-shutdown actions that a power event gets.

Already covered, so no release needed: product information that vanished after a driver restart (upstream #117), since every poll reads the full variable list again.

Done:
- **Groups:** a third redundancy mode, `Groups`. The coordinator now treats all three modes as groups: Any is a group per UPS, All one group of every UPS, Groups the named ones plus a group for each ungrouped UPS. A group carries the computer while one of its UPSes is fresh and not down. A countdown starts once a group with a UPS that reached its limits can't carry it, unless a UPS in that group is unknown and still in its 30-second grace. It is cancelled once every group behind it can carry the computer again; it only becomes uncancellable (FSD, low-battery flag) through the UPSes of a group that can't. Settings keeps a UPS in one group at most and drops empty groups and unknown UPSes.
- **An action per UPS:** `UpsProfile.Action`, null for the default. A countdown carries the action it will take, the most thorough of its UPSes' (shut down, then hibernate, then sleep), and the countdown window, the integrations and the power action use it.
- **Schedules:** `PowerSchedule` (days, local time, action, countdown 1 to 60 minutes), checked every 15 seconds and started within two minutes of its time, at most once a day per schedule, kept in `schedules.json` so a restart it caused can't start it again; times that a change to summer time skips are skipped. A scheduled countdown can be postponed and cancelled, isn't cancelled by mains power and doesn't quiet any UPS when cancelled. A power event's countdown supersedes it, without a "cancelled" event or actions. Restart (`shutdown /r`, recorded as planned) is a new action, for schedules only.
- **Settings:** the group editor under Several UPSes, the per-UPS action under This computer is powered by this UPS, and the schedules at the bottom of the Shutdown page, with the next run shown. Event log and Recent events name a schedule's countdown as WinNUT-ng's own.
- **Translations** of the new strings into all 24 languages.
- Tried in the app against FakeUpsd, in test mode: a schedule starting its restart countdown on time, a low battery on both UPSes of a group taking over from it with Shut down winning over the other UPS's Hibernate, removing the group in Settings, and one UPS then starting a countdown alone. The development machine can't hibernate, so its per-UPS Hibernate fell back to Shut down, as it should; the hibernate path itself is covered by tests.

## 3.8.0: battery health and energy use (released)

Users keep a history to see how often the power fails and to notice the battery ageing (upstream #245), and the commercial tools (PowerChute, PowerPanel) track battery replacement and energy use. WinNUT-ng already records the readings; this release reads them for the battery and the power drawn.

- **Battery age:** the battery's date from the UPS (`battery.date`, else `battery.mfr.date`), or a date typed in when the UPS reports none or the battery was changed. A reminder when it reaches a replacement age you set per UPS, besides the UPS's own replace-battery flag, which already raises an event.
- **Battery tests on record:** every test result (the scheduled test from 3.4, one started from Commands, and `ups.test.result` changes the UPS reports by itself), with the date, in the History window and the event log.
- **How the battery holds up:** for each outage, the load and how fast the charge fell, compared with earlier outages at a similar load. Shown as a trend, not a verdict, since short outages and estimated values say little; values the UPS doesn't report are left out, never guessed.
- **Energy:** the history also records watts (measured, or estimated from load and rated power, and marked as estimated). The History window shows kWh per day and month, with an optional price per kWh, and the CSV export includes it.
- **Energy for Home Assistant and Prometheus:** a kWh total per UPS, as an MQTT sensor that Home Assistant's Energy dashboard accepts, and as a Prometheus counter.
- **Translations** of the new strings into all 24 languages.

Done:
- **Energy:** `EnergyMeter` adds up each UPS's watts between fresh readings at most two minutes apart (the average of the two, times the time between), never across a gap, a stale reading or a lost connection. Per local day, kept for two years in `energy.json`, saved every five minutes and on stop, with a total that only grows. A day is marked estimated when any of its watts came from the load and rated power. The engine serves the days over the service pipe (`energy`), open to every local user like the samples.
- **History → Energy:** kWh per day (31) or month (24), per UPS or all together, with a bar per row, totals for 30 days and 12 months, the cost from **Settings → Display → Price per kWh** and its currency, and a CSV export of every day.
- **MQTT and Prometheus:** `energy` (kWh) in each UPS's JSON and a Home Assistant sensor with `device_class: energy` and `state_class: total_increasing`; `winnutng_ups_energy_joules_total`, typed as a counter (metrics ending in `_total` now are).
- **Battery age:** `UpsProfile.BatteryDate` (entered) wins over `battery.date`, then `battery.mfr.date`, read as ISO, with slashes, or APC's month first; placeholders, dates before 1990 and future ones are ignored. `BatteryReplaceYears` (0 for none, up to 20; Settings offers 2 to 10) raises the new event `BatteryAgeReached` once the battery is that old, then every 30 days while its date stays the same, kept in `battery-reminders.json`. Shown in Recent events, as a notification and in the event log, and actions can run on it.
- **Outages:** each record keeps the first and last charge the UPS reported on battery (not an estimate) with their times, and the average load; the CSV has them and the charge fall per minute. An outage tells something when it lasts at least 3 minutes, starts from at least 80 %, loses at least 3 points and has at least 5 % load; the latest one is compared with the earliest one at a similar load (within 5 points or a quarter) at least 30 days before it.
- **History → Battery:** per UPS the age and its source, the replacement date or how overdue it is, the UPS's own replace flag, the last test and the comparison; below, every battery test of the last year.
- **Translations** of the new strings into all 24 languages.
- **Tried in the app** with FakeUpsd (one UPS reporting `battery.date`, one `battery.mfr.date` and real watts), in German: the Energy tab with seeded days, estimated rows and the cost; the replacement event in Recent events; a real 4-minute outage compared with one 60 days earlier (1.5 against 3.0 % a minute at 22 % load, flagged); the new Settings fields. The replacement list now has its own row, since it wrapped under the date.

## 3.9.0: coming back after an outage (released)

What happens once the power returns, which today is left to the user.

- **Start again when the power returns** (upstream discussion #95): the PC was shut down but its UPS kept it powered, so "restore on AC power" in the firmware never fires. Optionally, as the last step before shutting down, ask the UPS to cut its output after a delay and turn it on again when mains returns (`shutdown.return`, with `ups.delay.shutdown`), so the computer starts. Off by default, per UPS, with a clear warning that it cuts everything on that UPS, and only with a login allowed to send the command. Normally the NUT primary does this; the setting is for setups where nothing else does.
- **Wake other computers:** a Wake-on-LAN event action, for example to wake a NAS or a second PC once mains has been back for a set time.
- **Windows Event Log:** power, connection and shutdown events also go to the Application log under the source WinNUT-ng, so monitoring tools that read the Event Log see them. The installer registers the source.
- **Translations** of the new strings into all 24 languages.

Done:
- **Start again when the power returns:** `UpsProfile.ReturnAfterShutdown` and `ReturnDelaySeconds` (120 s by default, 30 to 900). `PowerReturn` sets `ups.delay.shutdown` unless it already matches; where the UPS won't let it be set, it goes ahead only if the UPS's own delay is at least as long. Then it sends `shutdown.return` with the stored login. The engine asks every UPS that powers this computer and has the option on, in parallel and for at most 20 s, after the pre-shutdown programs and before the power action, for a power problem only and only before shutting down or hibernating (not sleep, not a schedule). The answer is the new event `PowerReturnRequested` or `PowerReturnNotRequested`, shown in Recent events and Activity, and actions can run on it. A refusal never stops the shutdown. Test mode only logs it. Settings asks for a login and warns that everything on the UPS loses power.
- **Wake-on-LAN:** a fourth action type. MAC addresses in any common form, sent three times to UDP port 9 (or another) as a broadcast from each local IPv4 network's own address, or to an address or host name typed in. Not run in test mode by default. A new one waits 5 minutes after **Power restored**; a power failure now calls off a waiting **Power restored** run, as power returning already called off a waiting **Power failure** run.
- **Windows Event Log:** `WindowsEventLog` copies UPS events (1000 + the event), the power action (2000 + the outcome) and failed or refused actions (3000 + the outcome) to the Application log through `ReportEvent`, in English, with warnings and errors by kind. The MSI registers the source WinNUT-ng with .NET's `EventLogMessages.dll`. Written by the service, or by the tray app when no service runs; not by the demo or a copy run with `WINNUTNG_HOME`, and nowhere the source isn't registered. **Settings → General → Logging** turns it off.
- **Translations** of the new strings into all 24 languages.
- **Tried in the app** with FakeUpsd, in test mode: an outage with the low-battery flag logged "would ask Rack to turn its output off in 60 s" before the simulated shutdown; Settings refused the option without a login and a 10 s delay; the Wake-on-LAN action's Test sent its packets; a waiting **Power restored** run was listed. Writing to the real event log and the MSI's registration of the source weren't tried, since both need an administrator.

## 3.10.0: other machines, VMs and more ways to be told (released)

What RESEARCH.md found that users ask for and WinNUT-ng still can't do: reaching the other machines on the same UPS, looking after Hyper-V guests, and the notification services people use.

- **Remote command over SSH** (upstream #92: shutting down a UniFi NVR before the PC): a fifth action type next to program, webhook, email and Wake-on-LAN. Host, port, user, a private key or password (encrypted like the other action secrets), and the command, with `{ups}`, `{event}` and the other placeholders. The server's host key is shown and pinned the first time, as the NUT certificate is, and a changed key stops the action. Presets for a Linux or NAS host (`sudo poweroff`), Windows with OpenSSH (`shutdown /s /t 0`) and Synology. A time limit, and the output in the event log. With SSH.NET (MIT), so it works the same as SYSTEM in service mode, where `ssh.exe` would need keys in SYSTEM's profile. Runs before this computer's own countdown ends, so a NAS or second PC gets its share of the battery.
- **Hyper-V guests** (discussion #161: the goal was to shut down a Hyper-V server): when this computer starts shutting down, first save or shut down its running VMs, per VM or all, with a time limit, through WMI (`root\virtualization\v2`). Hyper-V already applies each VM's own "automatic stop action" during Windows shutdown; this starts it earlier, while there is battery to spare, shows progress in the countdown, and falls back to Hyper-V's own handling when the time is up. Service mode only, since it needs an administrator. This isn't the "hypervisor awareness" of upstream #76 (choosing the NUT server by the VM's host), which stays out of scope.
- **More webhook presets:** Telegram (`sendMessage` with a bot token and chat id), Pushover (application token and user key, with the priority raised for low battery and shutdown) and Microsoft Teams (a Workflows webhook with an Adaptive Card; Office 365 connectors are retired). Telegram's token is in the URL, which is kept encrypted like the other presets' URLs; Pushover's keys are in the body, which isn't.
- **Status for scripts:** `WinNUT-ng.exe --status [--json]` prints each UPS's state from the running app or service over the pipe, as `--import` already prints to the console, with an exit code a script can test: 0 on mains, 1 on battery, 2 low battery or a shutdown under way, 3 no connection. The same JSON at `/status.json` on the Prometheus listener, when it is on.
- **Chart zoom:** drag to zoom into a stretch of the History chart, double-click to go back, as the Rust client has.
- **Translations** of the new strings into all 24 languages.

Done:
- **SSH:** `EventActionType.Ssh` with `SshActionSettings` (host, port, user, command, a time limit of 60 s by default, 5 to 600) and three secrets, the password, the private key and its passphrase, encrypted like the other action secrets. `SshRunner` connects with SSH.NET, tries the key and then the password (also for keyboard-interactive), and runs the command with its exit code and up to 8 KB of output in the log. It refuses to run until a host key is trusted, and refuses a changed key, naming both. Settings shows the server's key (**Check host key**, which connects without logging in) and trusts it. Placeholder values in the command keep only letters, digits, spaces and `. , : @ % + - _ /`, so a UPS name or a server's message can't add a command in a Unix shell or cmd.exe. Not run in test mode by default; a new one runs on **Shutdown countdown started**. Presets: Linux or NAS (`sudo poweroff`), Synology (`sudo synopoweroff`) and Windows with OpenSSH (`shutdown /s /f /t 0`).
- **Hyper-V:** `PowerSettings.VirtualMachines` (on or off, save or shut down, names or every running guest, a time limit of 180 s, 30 to 1800). `WmiHyperV` lists the running guests in `root\virtualization\v2`, shuts down through `Msvm_ShutdownComponent` and saves through `RequestStateChange`, and a guest without integration services is saved instead. The engine runs it at the end of the countdown alongside the pre-shutdown programs, for shutting down and hibernating, and waits for both. Service only; the Settings section is off in tray mode, with a note. Test mode logs the guests it would stop.
- **Presets:** Telegram, Pushover and Microsoft Teams (an Adaptive Card for a Workflows webhook). The new placeholder `{priority}` (and `WINNUTNG_PRIORITY`) is 1 for low battery, overload, a forced shutdown and the shutdown starting or about to happen; Pushover's preset sends it as its priority. Pushover's keys are in the body, since its documentation doesn't promise them in the query string.
- **Status:** `--status [--json]` reads a status pipe that the service (open to every local user, read only) and the tray app (this user only) serve, checking that the pipe's server runs in session 0 or this session. Exit codes 0 on mains, 1 on battery, 2 for a low battery or a shutdown under way, 3 for no connection or no UPS, and 4 when nothing answers. `/status.json` on the Prometheus listener serves the same JSON.
- **Chart zoom:** dragging at least 8 pixels zooms into that stretch (at least 5 minutes) and loads its readings at their full detail; double-click or **Show the whole range** zooms out.
- **Translations** of the new strings into all 24 languages.
- **Tried in the app** with FakeUpsd, in tray mode: `--status` (exit 0 on mains, 1 on battery, 4 with nothing running) and `/status.json`; a new SSH action starting on **Shutdown countdown started**, its preset, **Check host key** against a port nobody listens on, and Save refused first for the missing login and then for the untrusted key; the Telegram, Pushover and Teams presets; the Hyper-V section greyed out with its note; zooming the chart into an outage and back. SSH against a real server and Hyper-V weren't tried, since the development machine has neither sshd nor Hyper-V.

Looked at and left out for now:

- **Running a local NUT server for a USB UPS.** Official NUT for Windows has no installer or GUI, and 2.8.5's `winhid` backend no longer needs Zadig, so WinNUT-ng could install and manage `upsd` and the driver, as the Electron client does. It is a large piece of work (drivers, `ups.conf`, upsd's own users and updates) and `winhid` can't yet send commands. Worth reconsidering once `winhid` is complete and if users ask; direct USB without NUT stays out of scope.
- **Importing WinNUT 1.x ini files** (upstream #121): gawindx's 2.0 already reads them, and WinNUT-ng imports 2.x settings.
- **SNMP traps** (PowerPanel Business): no requests from users; MQTT, Prometheus and webhooks cover monitoring systems.

## 3.11.0: trusted updates and fewer false alarms (released)

What 3.10's testing turned up: **Update now** and the service trust any release on the GitHub account, a UPS behind NUT for Windows can report flags that aren't true, and the only real server the tests meet is a person pulling a plug. Upstream's tracker has nothing new since 2026-11-24, so this release is about trust rather than new features.

- **Signed releases.** Each release also carries `SHA256SUMS`, the hashes of its four files, and `SHA256SUMS.sig`, an SSH signature (`ssh-keygen -Y sign -n winnut-ng-release`) made with an Ed25519 key that never goes to GitHub, not even as a CI secret. Then a stolen GitHub account or a changed workflow can publish a release but not sign it. The app and the service carry the public key, with room for a second so the key can be changed, and check the signature with BouncyCastle's Ed25519, which SSH.NET already brings, so no new dependency. The downloaded file must match the signed hash as well as GitHub's own digest. From the first signed release on, an update without a valid signature is refused, with a message that says to download it by hand and check it. 3.10 and older can't check, so they reach the first signed release as they do today. A script downloads a draft's files, writes `SHA256SUMS`, signs it and uploads both, as a step of cutting a release. Decided 2026-12-07: the key that signs the tags (Ed25519, `SHA256:Ogg/axqTlABY/cSccpYMUPbPdlsq54e7lWNx046IjA8`), so releases are signed on the machine where they are cut, claude-2, with no step by hand. It guards against a stolen GitHub account, not against that machine being taken over. The second key the app carries is a spare, kept offline, for when this one is lost or has to be replaced. The README's **Updating** section and the releases' known limitations then change. This isn't Authenticode signing: SmartScreen still warns.
- **Real NUT in CI.** A Linux job installs NUT from Ubuntu's packages and runs `upsd` with `dummy-ups`, a few users and a TLS certificate. NutSharp's tests (cross-platform) get a category that runs against it: `LIST UPS`, `VAR`, `CMD` and `RW`, `GET`, `LOGIN` and its refusals, STARTTLS with a pinned certificate, `DATA-STALE` when the driver is stopped, and `upsd` restarting. The `.seq` files include real sequences, starting with the office UPS's pull test (`OB CHRG` flickering to `DISCHRG`, `CAL DISCHRG` on return, the false `ALARM` and `RB`). The Windows tests replay the same files reading by reading, so the event detector and the shutdown countdown see them too, since the engine is Windows-only.
- **Ignore a UPS's false flags.** Per UPS, **Ignore these status flags**: `RB`, `ALARM` and the other flags that don't decide a shutdown, never `OL`, `OB`, `LB` or `FSD`. An ignored flag raises no event, notification, action or Event Log entry, and doesn't count towards battery health. The main window still shows it, marked as ignored; `--status`, MQTT and Prometheus report the UPS's status as it is. A hint appears when a UPS contradicts itself, such as `ups.alarm` *No battery installed!* with the battery charged: it names NUT for Windows' winhid ([networkupstools/nut#3717](https://github.com/networkupstools/nut/issues/3717), fixed by NUT 2.8.6's `winhid_layout` option) and offers the setting. The office APC Back-UPS XS 1500M reports *replace battery* this way.
- **Urgent events stand out on ntfy and Gotify** (not in 3.11.0; done since, for the next release). Their presets send every event at the same priority; Pushover's already raises it for urgent events (`{priority}` = 1). ntfy's preset moves to ntfy's JSON form so that it can carry a priority, high (4) for urgent events and default (3) otherwise, and Gotify's sends 8 or 5. That needs a way to write both values in the template, as `{priority}` is only 0 or 1. Existing actions keep their body; **Start from** again picks up the new one.
- **Translations** of the new strings into all 24 languages.

Done:
- **Real NUT in CI:** the **Real NUT server** job, with upsd 2.8.4 from Ubuntu's packages and `tests/nut/start-upsd.sh`, runs 14 tests: the read commands and errors, logins, SET with tracking, STARTTLS with a pinned certificate and refused without one, `DATA-STALE` from a paused driver, a stopped driver, upsd restarting, and the office outage played by dummy-ups. They skip elsewhere, and fail in CI if the server didn't start. `tests/nut/start-upsd.ps1` runs them, without TLS and the process ones, against NUT for Windows; tried with 2.8.5. On Windows the office outage replays through the event detector and the countdown: one power failure and one return though the UPS never reports `OL`, `RB` reported again after it flickers, and a countdown called off.
- **Signed releases:** `tools/sign_release.py <version>` downloads a draft's files, checks them against GitHub's digests, writes `SHA256SUMS`, signs it with git's tag-signing key, checks it with `ssh-keygen -Y verify` against `src/WinNutNg.Core/Updates/release-signers` and uploads both; `--check` checks a release. The app carries `release-signers` and checks the signature with BouncyCastle's Ed25519 (`ReleaseSignature`) before it downloads the file. **Update now** and the service then refuse an unsigned release, a signature by another key or for another namespace, a file replaced after signing, and an older release's list. Tested against signatures made by `ssh-keygen` and, with the release key, by the script on 3.10.0-rc.4 (not uploaded). `release-signers` also holds the spare key (`SHA256:62hy9u42…`), made on 2026-12-08, to be kept offline. 3.11.0 is the first signed release.
- **Ignore a UPS's false flags:** **Status flags to ignore** under each UPS in Settings, for `RB`, `ALARM`, `OVER`, `BYPASS`, `CHRG` and `DISCHRG`; `CAL` stays out too, since it decides whether the UPS is on mains. The monitor leaves ignored flags out of the status everything acts on and keeps them apart, so the service sends them to the app; MQTT, Prometheus, `--status` and programs get `ups.status` as sent. Each reading is compared with the last one as if both ignored the same flags, so saving the setting reports nothing. The hint for *No battery installed!* with a charged battery points to the setting in words, and names winhid only when `driver.version.usb` or `driver.flag.winhid` says so. Tried on the office UPS: the hint, then *Replace battery (ignored)* and *Alarm (ignored)*, a green status and no event on saving.
- **ntfy and Gotify priority** (after 3.11.0, for the next release): templates take `{priority:4:3}`, the first value for an urgent event and the second otherwise. ntfy's preset keeps the plain-text form and sends `Priority: {priority:4:3}` as a header, rather than moving to ntfy's JSON form as planned: that form needs the topic in the body, which isn't stored encrypted as the URL and headers are. Gotify's sends `{priority:8:5}`.

## 3.11.1: the first signed update, seen working (released)

A small release whose main job is to be the first update that **Update now** checks the signature of: 3.11.0 can only be tested against a real signed release newer than itself.

- **ntfy and Gotify priority** (done, see 3.11.0's Done list): `{priority:4:3}`, and presets that send urgent events at high priority.
- **Log the signature check.** The app and the service log that the release's signature is valid and which key made it (its fingerprint), and why one was refused. Without it a signed update leaves the same trace in the log as an unchecked one.
- **The test, on this development machine** (service mode, the office UPS):
  1. Before 3.11.1: update from 3.10.0-rc.4 to 3.11.0 with **Update now**. That is also the first real run of rc.4's service-mode install (no permission prompt, no installer window), and of the update from a version that checks only GitHub's SHA-256.
  2. Cut 3.11.1: tag, CI's draft, `tools/sign_release.py 3.11.1`, `--check`, notes, publish. Never publish before signing.
  3. **Update now** on 3.11.0: the service's log should name the release key's fingerprint, then install as in step 1, and the app should come back as 3.11.1.
- Tried on 2026-12-12 with the log line: a portable build labelled 3.10.0 found the published 3.11.0, logged *Release 3.11.0 is signed by SHA256:Ogg/axqT…*, replaced its exe and came back as 3.11.0. Steps 1 and 3 done the same evening, with **Update now** in service mode and no permission prompt or installer window either time. The app's log: the service installed 3.11.0 over 3.10.0-rc.4 at 22:19, then 3.11.1 over 3.11.0 at 23:04, 13 s from *3.11.1 is available* to the app back on 3.11.1 and connected to service 3.11.1. The 3.11.0 service downloads the MSI only after the signature checks out, so that was the first signed update. It couldn't log the key: the log line is new in 3.11.1, so it first shows when 3.11.1 updates to a later release.
- Refusals (an unsigned release, another key, a replaced file) stay covered by the tests and by the check of a build labelled rc.3 against the unsigned rc.4; no unsigned release is published to try them.

## After 3.7.0: real-world tests and what else is open

What earlier releases left open. Reports from users can bring any of it forward. [docs/real-world-tests.md](docs/real-world-tests.md) turns it, and 3.10's SSH, Hyper-V and presets, into a step-by-step checklist.

**A real sleep and wake test.** Sleep and wake (3.0.0-rc.3) and the check of what the computer can do (rc.4) are covered by tests, but haven't been tried on a computer that can sleep: the development machine supports no sleep state. Moved here from 3.0.0.

- Sleep and resume on a real computer that can sleep, with two UPSes in "only when no UPS can carry this computer" mode, with Sleep as the action, and with a wake by timer while nobody is at the computer.
- On a computer with Modern Standby, and on one with S3, so that both answers of the capability check are seen.

**The rest of the service's automatic install** (from 3.2.0). Tried on a real install: set to 1:00, the service updated 3.2.0-rc.2 to 3.2.0 by itself at 1:00, kept running as an automatic service, and WinNUT-ng closed and started again in the logged-on user's session. Still to see:

- ~~The service's log for that install.~~ Seen on 2026-12-06, when the service updated 3.6.0 to 3.9.0 at 19:04 by itself: *installing 3.9.0, after closing the app in 1 session(s)*, *now running 3.9.0*, *started the app again in session 1*. It installs a few minutes into the hour, not on the hour. The same test found that in service mode the tray app wrote its older per-user settings back over what Settings saved, losing **Include pre-releases** (fixed in 3.10.0-rc.2).
- WinNUT-ng closing and starting again in another user's session too.
- Holding back while a UPS is on battery, and trying again within the two hours.

**Checklist part 2** (Event Log and `--status`), 2026-12-06 on 3.10.0-rc.1, pulling the plug of an APC Back-UPS XS 1500M behind NUT for Windows 2.8.5 (winhid): event **1000** with a readable message, and `--status` *on battery* with exit code **1**. But no **1001**: that UPS came back as `CAL DISCHRG`, never `OL` (NUT's `onlinedischarge_calibration` reports `CAL` in place of `OL`), so mains returning wasn't seen and a running countdown wouldn't have been called off. Fixed in 3.10.0-rc.3 by counting `CAL` without `OB` as mains. Its false `ALARM`/`RB` flags come from NUT's winhid reading that model's status bits in the wrong order ([networkupstools/nut#3717](https://github.com/networkupstools/nut/issues/3717), fixed on NUT's master by its `winhid_layout` option, not in a release yet).

**Real-world tests of 3.3 to 3.7.** Released after tests in the app against FakeUpsd and a real upsd 2.8.5; still to see:

- `--machine` and the MSI's `SETTINGSFILE` import on an elevated install (3.3).
- The commands and the scheduled battery test against a real UPS, and in service mode (3.4).
- The chart and event log in service mode, with a few real outages recorded (3.5).
- MQTT into a real Home Assistant and `/metrics` into a real Prometheus, from an installed service (3.6).
- A scheduled restart that really restarts, and a UPS's own Hibernate on a computer that can hibernate, from an installed service (3.7).

**A local NUT server for a USB UPS** (after NUT 2.8.6). Install and manage NUT for Windows for a UPS on this computer's USB, as the Electron client does: the `winhid` driver, `ups.conf`, `upsd` and its users, and NUT's own updates, set up from the first-run setup. Left out of 3.10 because 2.8.5's `winhid` can't send commands; planned once NUT 2.8.6 is released with writes and the `winhid_layout` fix. Direct USB without NUT stays out of scope.

**NutSharp on nuget.org** (from 3.6.0). Publish 1.0.0 with the **Publish NutSharp** workflow (needs the `NUGET_API_KEY` secret), then set it as the package validation baseline (`PackageValidationBaselineVersion`) so a breaking change fails the build. Whether to tell upstream and Coco.Nut about it is still open.

**Weblate's approval** (from 3.1.0). The project's Libre trial was due to end on 2026-12-17; in December 2026 Weblate extended it by three months, so the project can be re-evaluated for Libre hosting in early March 2027, once WinNUT-ng has its three months of active development (the repository dates from 2026-12-02). Nothing to do until then. If the re-evaluation fails, move to another plan or host before the extension runs out; the JSON files in the repository stay the source of truth either way.

## Distribution

Packages for all three are in `packaging/`, filled in for a release by `tools/make_packages.py`, and tested with rc.1.

- **WinGet:** `winget install` still delivers WinNUT 2.0. winget-pkgs is slow to accept a project only months old, so submit with 3.0.0 or later, once the project has been around a while.
- **Scoop:** the portable build, from a bucket in this repo (`scoop bucket add winnut-ng https://github.com/dmang-dev/winnut-ng`). Tray mode only. Publish by committing `bucket/winnut-ng.json` for each release.
- **Chocolatey:** the MSI, with `--params "/Service"` for the service. Needs a Chocolatey account to `choco push`, then community moderation.
