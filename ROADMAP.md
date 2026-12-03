# Roadmap

Where WinNUT-ng is going, release by release. The research behind it (upstream issues, other Windows NUT clients, known problems) is in [PLAN.md](PLAN.md); what has shipped is in [CHANGELOG.md](CHANGELOG.md).

| Release | Theme | Status |
|---|---|---|
| 3.0.0-alpha.3 | Make shutdown decisions trustworthy | Released |
| 3.0.0-alpha.4 | Harden the NUT client | Released |
| 3.0.0-beta.1 | Windows service mode | Released |
| 3.0.0-beta.2 | Event actions and outage history | Released |
| 3.0.0-rc.1 | Per-UPS power policy | Released |
| 3.0.0 | Fixes only, after rc.1 | Planned |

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

## Later

- An INSTCMD panel (battery test, beeper) and SET VAR for writable variables. The library already supports both.
- LAN discovery of NUT servers.
- A history chart and an exportable event log.
- Left out of 3.0.0: named groups of UPSes ("both of A and B, or C"), a power action per UPS, and importing settings from the command line for deployment.

## Distribution

- Publish a WinGet package; `winget install` still delivers WinNUT 2.0. The manifests are ready (`packaging/winget`, filled in by `tools/make_winget.py`), but winget-pkgs is slow to accept a project only months old, so submit them with 3.0.0 or later, once the project has been around a while.
- Once in beta, ask the authors of popular install guides (Synoforum, Unraid) to mention WinNUT-ng.
