# Design: 3.0.0, per-UPS power policy

Status: **built** on 2026-12-03, as agreed on 2026-12-02 with the proposed answer to each open decision (to be released first as 3.0.0-rc.1). Notes marked *As built* say where the code differs from the plan or adds to it. The scope comes from [ROADMAP.md](../ROADMAP.md#300-per-ups-power-policy); the requests behind it are in [RESEARCH.md](../RESEARCH.md) (upstream #90, #69, PR #241, #136, #121, #224).

## Goals

- **Per-UPS limits**: each UPS that powers this computer can have its own charge, runtime and time-on-battery limits, instead of one global set.
- **Redundant power supplies** (#90): shut down when *any* UPS that powers this computer triggers (today's behaviour), or only when *all* of them are down.
- **Per-UPS power and battery values** (#69, PR #241, #136): rated VA, rated watts and power factor for the watts shown, and battery voltage limits for the charge estimate and the gauge.
- **Settings export and import** (#121): to a file, without the passwords or with them encrypted by a passphrase.
- **A password that can't be decrypted** (#224) is reported, with a way to enter it again, instead of failing quietly.

Not in 3.0.0: named groups of UPSes, a per-UPS power action (sleep for one UPS, shut down for another), a command-line import, and a history chart.

## 1. Per-UPS limits

Today `ShutdownPolicy.Evaluate(snapshot, PowerSettings)` reads seven trigger settings from the global `PowerSettings`:

| Setting | Default |
|---|---|
| `BatteryChargeFloorPercent` | 30 |
| `RuntimeFloorSeconds` | 120 |
| `OnBatteryLimitMinutes` | 0 (off) |
| `TrustEstimatedValues` | off |
| `ShutdownOnLowBatteryFlag` | on |
| `RespectForcedShutdown` | on |
| `ServerLostSeconds` | 0 (off) |

These move into a new `ShutdownLimits` class. Everything else in `PowerSettings` describes what this computer does once a shutdown is decided (power action, force close, countdown, postpone, test mode) and stays global.

- `UpsProfile.Limits` is a `ShutdownLimits?`. Null means **Use the default limits**, the ones on the Shutdown page. Ticking **Own limits** for a UPS copies the defaults into it as a starting point.
- `PowerSettings` keeps its flat properties as the defaults and gains a `ShutdownLimits Defaults` view of them. The settings file therefore keeps its shape: no migration, `SchemaVersion` stays 1, and going back to beta.2 keeps the default limits (it drops only the per-UPS ones).
- `ShutdownPolicy.Evaluate(snapshot, ShutdownLimits)` and the coordinator's server-lost timer use `profile.Limits ?? settings.Defaults`.

**UI.** On the UPSes page, under **This computer is powered by this UPS**, a **Use its own shutdown limits** check box shows the same fields as the Shutdown page. (A check box, not two radio buttons: a WPF radio group writes back to the previously selected UPS when the selection changes.) The Shutdown page says its limits are the defaults; both pages share one template bound to a `ShutdownLimits`, and the Settings window edits a copy of the defaults that `Build` writes back.

## 2. Any or all

Today the coordinator starts a countdown when any UPS with `PowersThisComputer` triggers. A computer with two power supplies on two UPSes should keep running while either UPS can still carry it.

A new global setting on the Shutdown page, shown when two or more UPSes power this computer:

> **When several UPSes power this computer, shut down when:** ◉ any of them runs low ○ all of them are down

`PowerSettings.Redundancy` is `Any` (the default, today's behaviour) or `All`.

As built: a drop-down in a **Several UPSes** section, always shown, with a help line saying it only matters when more than one UPS powers this computer. Hiding it would mean watching every UPS's check box from the Shutdown page.

### What "all" means

Each UPS that powers this computer is, at any moment, one of:

- **Triggered**: `Evaluate` returns a trigger for it (charge, runtime, time on battery, low-battery flag, FSD), or its server-lost timer has fired.
- **Healthy**: fresh data and no trigger. Being on battery above the limits still counts as healthy.
- **Unknown**: no fresh data (not connected yet, lost, stale) and no server-lost trigger.

In `All` mode a countdown starts when **at least one UPS is triggered and none is healthy**, and no UPS became unknown less than 30 s ago (see below). An unknown UPS doesn't hold the shutdown back, because a UPS that died takes its server's answers with it, and it doesn't start one, because a network fault on both servers mustn't shut a computer down that is on mains. If every UPS is unknown, nothing happens unless the server-lost fail-safe is on, as in `Any` mode.

The countdown is cancelled as soon as one UPS is healthy again (reason `PowerRestored`, or `ServerReachable` when it was down because its server was lost).

- **Down is sticky.** A triggered UPS stays down until `ShouldCancel` says it is back on mains (with FSD cleared), or, if its server was lost, until it answers. Otherwise a runtime reading that rises when the load drops would stop and start the countdown.
- **A grace period for unknown UPSes** (found while building). At start, and after Save restarts the monitors, the UPSes don't all answer at once. If a low UPS answered before a healthy one, "unknown doesn't hold back" would shut the computer down. So a UPS that has just become unknown (not answered yet since its monitor started, or just lost) still holds a shutdown back for `ShutdownCoordinator.UnknownGrace`, 30 s. The engine tells the coordinator the UPS list with `SetUpses` at start and on every settings change.
- **FSD** in `All` mode counts as that UPS being triggered, not as an order for this computer: the primary is about to cut that UPS's output, and the other power supply carries on. If you registered this computer with that UPS (`LOGIN`), the primary waits for it at most its `HOSTSYNC` time (15 s by default) and then goes ahead.
- **Cancel** suppresses the user's own limits on every triggered UPS, each until it is back on mains. A low-battery flag or FSD that remains keeps that UPS triggered.
- `PendingShutdown` gains `ProfileIds` (the triggered UPSes) and its `UpsTitle` names them all (as built, with commas: "UPS A, UPS B", which needs no translation). The trigger shown is the strongest of theirs: one that can't be cancelled wins.

The coordinator keeps the latest state of each powering UPS, so it can decide on every snapshot from any of them. In `Any` mode the logic stays as it is.

## 3. Per-UPS power and battery values

`UpsProfile.Power` is a `PowerOverrides` with nullable fields. An empty field means "use what the UPS reports":

| Field | Used for |
|---|---|
| `NominalWatts` | watts = load × rated watts |
| `NominalVa` | watts = load × VA × power factor |
| `PowerFactor` | the factor above, and with the UPS's own `ups.power.nominal`; 0.8 when empty, as today |
| `BatteryVoltageEmpty` | 0 % in the voltage-based charge estimate, and the gauge minimum |
| `BatteryVoltageFull` | 100 % in the estimate, and the gauge maximum |

The watts chain becomes:

1. `output.realpower`, then `ups.realpower`: measured, always first.
2. Load × `NominalWatts` (yours).
3. Load × `NominalVa` × power factor (yours).
4. Load × `ups.realpower.nominal`, then load × `ups.power.nominal` × power factor (the UPS's).
5. The input-nominal and current × voltage steps, as today.

So your values replace what the UPS says it's rated for, never what it measures. The **Power method** line in the details already says which step was used; it gains "from your rated watts" and "from your rated VA".

The charge estimate from battery voltage uses your empty and full voltages when set, then `battery.voltage.low` and `battery.voltage.high` from the UPS when it reports them, then today's 12 V-block guess from `battery.voltage.nominal`. An estimate still only triggers a shutdown with **Also act on charge and runtime that WinNUT-ng estimated** on.

`UpsSnapshot.FromVariables` takes the profile's `PowerOverrides`, so the app and the service compute the same numbers. As built, the snapshot keeps its overrides and the pipe's `SnapshotDto` carries them, since the app rebuilds every snapshot from its variables. A reported `battery.voltage.low`/`high` pair is used only if low is above 0 and below high.

The fields are text in the editor, parsed in the user's Windows number format: a WPF binding to a `double` parses as en-US whatever the language.

**UI.** On the UPSes page, a collapsed **Rated power and battery** section per UPS, with the five fields, each showing what the UPS reports as its placeholder.

## 4. Settings export and import

**⋯ → Settings → General → Export settings… / Import settings…**

### File

A `.winnut-ng.json` file, readable and diffable:

```json
{
  "format": "winnut-ng-settings",
  "version": 1,
  "exportedBy": "3.0.0",
  "settings": { "...": "the settings, with every Protected* field removed" },
  "secrets": null
}
```

The export asks: **Leave out passwords** (the default) or **Include passwords, protected by a passphrase**. With a passphrase, `secrets` holds every secret (UPS passwords, webhook URLs and headers, email passwords) as one encrypted JSON object, keyed `ups:{id}:password` and `{actionId}:{name}` (the action keys are the ones the pipe uses today):

```json
"secrets": { "kdf": "PBKDF2-SHA256", "iterations": 600000, "salt": "…", "nonce": "…", "tag": "…", "data": "…" }
```

AES-256-GCM with a key from PBKDF2-SHA256 at 600,000 iterations (OWASP's current figure), a random 16-byte salt and a 12-byte nonce. Both are in .NET (`Rfc2898DeriveBytes.Pbkdf2`, `AesGcm`), so no new dependency. The passphrase must be at least 8 characters and is asked for twice.

### Import

Import reads the file, asks for the passphrase if there are secrets (or offers to skip them), and loads the result **into the open Settings window**. Nothing changes until you press Save, so you can review it first, and the usual validation applies. Secrets become plain passwords in the editor and are encrypted with DPAPI for this user or this machine when saved, the same as typed ones. A file from a newer `version` is refused; unknown fields are ignored.

Everything is imported, including which UPSes power this computer. That fits #121's case of many PCs on one UPS, and you see it before saving.

As built: the export dialog only appears when the settings hold a secret; otherwise **Export settings…** goes straight to the file dialog. Import first asks to confirm that the window's content will be replaced, then for the passphrase, which is tried before the dialog closes; **Skip passwords** imports without them. Secrets can only come in through the encrypted part: any `protected*` value or marker written into the `settings` part by hand is dropped. A file may ask for 10,000 to 10,000,000 iterations; anything else is refused, so a hostile file can't make the app hang. Code: `SettingsTransfer` in Core.

### Service mode

The app only ever sees secrets masked as `(stored)`, so it can't export them itself. A new admin-only pipe op, `exportSecrets`, has the service build and return the encrypted `secrets` block; the app adds the settings it already has. As built, the request carries the passphrase, the keys still marked `(stored)` in the window, and any secrets typed in but not saved yet, so the export matches the window rather than the saved settings: a secret cleared in the window isn't exported. The passphrase travels over the local pipe, as passwords already do when settings are saved. Import needs nothing new: the Settings window already sends typed passwords and secrets to the service on Save.

## 5. A password that can't be decrypted

`SecretProtector.Unprotect` already returns null instead of crashing, so a settings file copied from another user or computer loads. But nothing tells you: the monitor logs in with no password and shows the server's ACCESS-DENIED.

- `UpsProfile.PasswordUnreadable` is true when `ProtectedPassword` is set but can't be decrypted.
- The monitor then skips the login and keeps monitoring, with the warning: "The password for this UPS was saved by another Windows user or computer and can't be read here. Enter it again in Settings."
- On the UPSes page, the password box is empty instead of showing as stored, with the same warning under it. Saving with a new password replaces it.
- Webhook and email actions already report this when they run. The Actions page gains the same warning for them.
- As built: in service mode the app only sees markers, so the service sends a second one, `(unreadable)`, for a secret it can't decrypt (`ServiceProtocol.MaskSecret`). Sent back unchanged it is kept, like `(stored)`, so the warning stays until a new value is entered. `SecretProtector.IsUnreadable` covers both.

## 6. Pipe protocol

`ServiceProtocol.Version` goes to 3:

- `PendingShutdown` gains `ProfileIds`.
- Settings carry `Limits`, `Power` and `Redundancy` (no code change: they're part of the settings JSON).
- New op `exportSecrets`, administrators only.

UPS passwords and action secrets already reach the service on Save (`passwords` and `Secrets` in `SetSettings`), so import needs no change there. The app already refuses a service with a different protocol version and says to install the same version of both; that stays.

## 7. Order of work

1. **Per-UPS limits.** `ShutdownLimits`, `UpsProfile.Limits`, `Evaluate` on limits, the UPSes page section. Tests: a UPS with its own limits triggers at its floor while another uses the defaults; server-lost uses the UPS's seconds; a file from beta.2 loads with the same behaviour.
2. **Any or all.** Coordinator state per UPS, the rule above, `PendingShutdown.ProfileIds`, protocol 3, the countdown and event text. Tests with two simulated UPSes: one low and one on mains doesn't start; both low starts; one low and one lost starts; both lost doesn't; one coming back cancels; FSD on one waits for the other; Cancel suppresses both; `Any` behaves exactly as today.
3. **Power and battery values.** `PowerOverrides`, the estimate chain, gauges, the UPSes page section. Tests for each step of the chain and the charge estimate.
4. **Unreadable password.** Monitor warning, settings and actions pages. Test with a value encrypted under a different entropy, which fails the same way.
5. **Export and import.** File format, crypto, the two dialogs, `exportSecrets`. Tests: round trip with and without a passphrase, wrong passphrase, tampered data (GCM tag), newer version refused, service-mode export as admin and denied for a standard user.
6. Strings in all seven languages, README (new sections, the Files table), CHANGELOG, design "as built".

Each step builds and passes its tests on its own and gets its own commit, as in beta.2.

## Open decisions

Each has a proposed answer.

1. **Release name.** 3.0.0 is the first stable release, and this is a lot of new shutdown logic to put straight into it. *Proposed:* ship this as **3.0.0-rc.1**, and release 3.0.0 after a while with only fixes.
2. **Per-UPS limits: the whole set or field by field.** *Proposed:* the whole set (**Use the default limits** or **Own limits**). Field-by-field inheritance is harder to read at a glance.
3. **Any or all: one setting or named groups.** Groups would allow, for example, "both of A and B, or C". *Proposed:* one setting. It covers #90, and groups can come later without changing the file format for people who don't use them.
4. **An unknown UPS in "all" mode.** *Proposed:* it neither holds back nor starts a shutdown (section 2). The alternative, treating unknown as down, shuts a computer on mains down when the network fails.
5. **FSD in "all" mode.** *Proposed:* it counts as that UPS being down, not as a shutdown order for this computer.
6. **Your rated values versus measured watts.** *Proposed:* measured `realpower` always wins; your values replace only the UPS's rated values.
7. **Default power factor.** PR #241 uses 0.95; WinNUT-ng uses 0.8. Many consumer UPSes are rated at 0.6 (for example 1500 VA / 900 W). *Proposed:* keep 0.8, so the numbers people see don't change, and let them set their own.
8. **Export crypto.** *Proposed:* AES-256-GCM with PBKDF2-SHA256 at 600,000 iterations, built into .NET. Argon2 would need a package.
9. **What import replaces.** *Proposed:* everything, loaded into the Settings window for review before saving.
10. **Command-line import** (for deploying to many PCs). *Proposed:* not in 3.0.0, since a passphrase on the command line ends up in logs; the file can be imported by hand, or copied as `settings.json` without passwords.
