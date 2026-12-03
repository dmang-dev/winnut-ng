# Roadmap

Where WinNUT-ng is going, release by release. The research behind it (upstream issues, other Windows NUT clients, known problems) is in [PLAN.md](PLAN.md); what has shipped is in [CHANGELOG.md](CHANGELOG.md).

| Release | Theme | Status |
|---|---|---|
| 3.0.0-alpha.3 | Make shutdown decisions trustworthy | Released |
| 3.0.0-alpha.4 | Harden the NUT client | Released |
| 3.0.0-beta.1 | Windows service mode | Released |
| 3.0.0-beta.2 | Event actions and outage history | Released |
| 3.0.0-rc.1 | Per-UPS power policy | Released |
| 3.0.0 | Fixes only, after rc.1 | Next |
| 3.1.0 | Ready for more languages | Planned |
| 3.2.0 | Easier setup and deployment | Planned |
| 3.3.0 | UPS control | Planned |
| 3.4.0 | History chart and event log | Planned |
| 3.5.0 | Power policy for complex setups | Planned |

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

## 3.0.0: fixes only (next)

- Fixes for anything reported against rc.1.
- Test two UPSes against the real service, with both any-or-all modes.
- After the release: commit `bucket/winnut-ng.json` (Scoop) and push the Chocolatey package. Submit to WinGet once the project is old enough (see Distribution).

From 3.1 on, each minor release gets one `-rc.1` on GitHub first. Package managers get the stable releases only.

## 3.1.0: ready for more languages

The groundwork from [PLAN.md, Translations](PLAN.md#translations), so that new languages can be added without code changes. New languages then ship in whichever release follows a native review; they don't wait for a theme.

- **Neutral culture names:** rename `de-DE` to `de`, `fr-FR` to `fr`, and so on (`zh-Hans` and `zh-Hant` for Chinese), so Windows set to de-AT, fr-CA or zh-HK no longer falls back to English. Map the old names in existing settings.
- **WPF `Language` follows the UI culture**, so Japanese and Korean get the right glyphs.
- **Whole sentences only:** one string per action instead of inserting a translated action name (`Event_Executing`, `Event_TestModeExecuted`), and count strings without plurals (`Variables_Count`).
- **Pseudo-localization** (+40 % length, accented characters) and fixes for what it finds: the Settings list (240 px), the dashboard's left column (300 px), the Variables columns, the countdown window (520 px).
- **Translator context:** a comment for each string.
- **Hosted Weblate** (Libre plan), with `strings.en.json` as the source. Generate `Loc.AvailableLanguages` from the files.
- **Native review of German first**, then the other five.
- Also: **check for updates every day** while the app runs, not only at start-up (upstream #175).

Then, as reviewers turn up: **es, pt-BR, it, pl, ja** (wave 1), **ko**. Arabic needs right-to-left layout first (3.5 or later).

## 3.2.0: easier setup and deployment

New users arriving from WinGet, Scoop and Chocolatey meet the setup problems that fill the upstream tracker (#79–#83, #96, #73, #194, #239, discussion #213).

- **LAN discovery of NUT servers:** probe port 3493 on the local subnets, then `LIST UPS` on each server found. UPS-Hub has it.
- **First-run wizard:** server (found or typed), login, UPS, then the shutdown limits, with the known fixes (Synology allow list and `ups` name, Asustor's `asustor`, UniFi login) at the step where they bite.
- **Demo mode** (`--demo`): a simulated UPS that goes on battery, so people can try WinNUT-ng, and the countdown, without a server. It also helps screenshots and testing.
- **Command-line import for deployment:** `WinNUT-ng.exe --import settings.json` and an MSI property (`SETTINGSFILE=...`) that imports on install, using the 3.0.0 export format.

## 3.3.0: UPS control

The protocol library already supports both; this adds the UI.

- **Instant commands:** a panel per UPS with what `LIST CMD` offers, the common ones first (battery test quick and deep, beeper on, off and mute, calibration), and the result of each. Commands like `load.off` and `shutdown.*` need a second confirmation.
- **Writable variables:** edit what `LIST RW` offers (for example `battery.charge.low`, `ups.delay.shutdown`, `input.transfer.*`) from the Variables window, with the type and range NUT reports.
- **Clear errors for the server's permissions:** `instcmds` and `actions = SET` in `upsd.users` are separate from monitoring, so say which one is missing.
- **Service mode:** commands go through the service and need elevation, like settings.
- Possibly: **a scheduled battery test** (monthly, say), which commercial tools offer.

## 3.4.0: history chart and event log

- **A chart** of charge, runtime, load and input voltage, per UPS, over the last day, week or month, with outages marked. Needs sampled storage beside the outage history, with a size limit.
- **An event log** that is kept across restarts, filterable, and exportable to CSV. Today the activity list lasts only until the app closes; the log file has the same events, mixed in with diagnostics.
- **The primary's time left** (upstream #244): an optional per-UPS setting "the server shuts down after N minutes on battery". The tray tooltip then shows both, such as "PC: 2:10, NAS: 3:40", and Settings warns when the PC's own limits would let the server go first.

## 3.5.0: power policy for complex setups

Left out of 3.0.0 to keep it small; worth doing only if users ask for it.

- **Named groups of UPSes:** "shut down when both A and B, or C, can no longer carry the PC".
- **A power action per UPS:** for example hibernate on one UPS and shut down on another.
- **Right-to-left layout**, if the Arabic translation (upstream #246) is ready by then.

## Not scheduled

- **MQTT and Prometheus:** Linux tools (Eneru, nutalert) export UPS data to home-automation and monitoring systems. A webhook action covers part of this today.
- **The protocol library as a NuGet package:** see [PLAN.md, Relationship with upstream](PLAN.md#relationship-with-upstream-and-coconut). Waits on decisions about its name and on contacting upstream.
- **Scheduled shutdown and restart** (PowerChute has it): Windows Task Scheduler already does this.
- Already covered, so no release needed: product information that vanished after a driver restart (upstream #117), since every poll reads the full variable list again.

## Distribution

Packages for all three are in `packaging/`, filled in for a release by `tools/make_packages.py`, and tested with rc.1.

- **WinGet:** `winget install` still delivers WinNUT 2.0. winget-pkgs is slow to accept a project only months old, so submit with 3.0.0 or later, once the project has been around a while.
- **Scoop:** the portable build, from a bucket in this repo (`scoop bucket add winnut-ng https://github.com/dmang-dev/winnut-ng`). Tray mode only. Publish by committing `bucket/winnut-ng.json` for each release.
- **Chocolatey:** the MSI, with `--params "/Service"` for the service. Needs a Chocolatey account to `choco push`, then community moderation.
