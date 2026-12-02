# Design: 3.0.0-beta.2, outage history and event actions

Status: **built** in 3.0.0-beta.2 (see [As built](#as-built) for where it differs). **Agreed** on 2026-12-02, with the proposed answer to each open decision (JSON Lines, `SmtpClient`, test-mode defaults as proposed, SYSTEM with the ACL check, 5 years). The scope comes from [ROADMAP.md](../ROADMAP.md#300-beta2-event-actions-and-outage-history); the requests behind it are in [RESEARCH.md](../RESEARCH.md) (upstream #92, #68, #144, #236, #245).

## Goals

- **Outage history** (#245): every power outage is recorded with its start, end, duration, lowest charge and runtime, and how it ended. You can view it and export it as CSV.
- **Event actions** (#92, #68, #236): on a power event, WinNUT-ng runs a program, calls a webhook or sends an email. An action can wait first and is called off if the condition clears. A pre-shutdown command runs before WinNUT-ng shuts the computer down.
- Both work the same in tray mode and in service mode, and both honour test mode.

Not in beta.2: a history chart, SSH or other built-in action types, actions that replace the shutdown, and per-UPS power policy (3.0.0).

## 1. One event stream, in the engine

Today the **app** turns snapshots into events (`UpsEventDetector`, called from `AppController.OnUpsChanged`) and only uses them for the Activity list and notifications. In service mode that means the service never sees an event, and the service is where actions must run.

So event detection moves into the engine:

- `MonitoringEngine` calls `UpsEventDetector` on every new snapshot. It also turns monitor state changes and coordinator callbacks into events, and raises one stream: `IUpsEngine.EventRaised(UpsEvent)`.
- `UpsEvent(Kind, ProfileId, UpsTitle, Time, Snapshot?, Detail?)`. The kinds:

  | Kind | When | Cleared by |
  |---|---|---|
  | `OnBattery` | OB appears | `OnLine` |
  | `OnLine` | OL appears after OB | — |
  | `LowBattery` | LB appears | LB gone, or `OnLine` |
  | `ForcedShutdown` | FSD appears | FSD gone |
  | `ReplaceBattery` | RB appears | RB gone |
  | `Overload` | OVER appears | OVER gone |
  | `ConnectionLost` | Connected → Reconnecting | `ConnectionRestored` |
  | `ConnectionRestored` | Reconnecting → Connected | — |
  | `ShutdownStarting` | the countdown starts | `ShutdownCancelled` |
  | `ShutdownCancelled` | the countdown is cancelled | — |
  | `BeforeShutdown` | the countdown has ended, just before the power action | — |

  "Cleared by" is what calls off a delayed action (section 3). The detector today reports only flags that appear; it is extended to also report the ones that go away (LB, FSD, RB, OVER), which clear an action without being events of their own.
- `EngineClient` gets the stream from the service over the pipe (new broadcast op `event`). The app's Activity list and notifications are built from the stream in both modes, so they show what the engine saw. The app's own detection is removed.

This is a refactor with no visible change; it lands first.

## 2. Outage history

### What an outage is

An outage starts at `OnBattery` and ends at the first of:

| End | Recorded as |
|---|---|
| `OnLine` | `PowerRestored` |
| WinNUT-ng carries out the power action | `Shutdown` |
| monitoring of that UPS is stopped or its settings change | `MonitoringStopped` |
| WinNUT-ng stopped without any of the above (crash, power cut, killed) | `Unknown` |

Each record: UPS (title and `ups@host:port`), start, end, duration, lowest charge, lowest runtime, whether a countdown started and its trigger, what happened to the computer (`Shutdown`: none, simulated in test mode, executed or failed), how it ended. Times are stored in UTC. A test-mode shutdown doesn't end the outage, since the computer keeps running.

Edge cases:

- **Already on battery at start:** the outage starts at the first reading and is noted `StartedBeforeMonitoring`, so its duration is a minimum.
- **Connection lost during an outage:** the outage stays open. If the next reading is OL, the end is the time of that reading and is noted `EndApproximate`.
- **Blips:** every outage is recorded, however short. The window can hide outages shorter than a chosen number of seconds.

### Storage

- **Proposed: JSON Lines, no new dependency.** `history.jsonl` in the data folder holds one line per finished outage. The data folder is `%APPDATA%\WinNUT-ng` in tray mode and `%ProgramData%\WinNUT-ng` in service mode, with the same ACL.
- The outage in progress is kept in `outage-current.json`. It is rewritten at start, when a new low is reached (at most every 10 s) and just before a power action. At start-up, a leftover current file is closed with its last-written time and `Shutdown` or `Unknown`. That way, an outage that ends in a shutdown is still recorded correctly.
- History is kept for 5 years. Older lines are dropped when the file is rewritten, at most once a day.
- The alternative is SQLite, as Coco.Nut uses. It's better for charts and queries, but it adds a native dependency to the single-file exe. JSON Lines is enough for a list and a CSV file, and a later chart can read it too.

### Viewing and export

- A **History** window, opened from the main window's ⋯ menu:
  - a table per UPS, newest first;
  - totals for the last 30 days and 12 months: outage count, time on battery, longest outage;
  - **Export CSV**.
- CSV columns: `ups`, `ups_id`, `start`, `end` (local time, ISO 8601 with offset), `duration_s`, `lowest_charge_pct`, `lowest_runtime_s`, `countdown`, `shutdown`, `ended_by`, `notes`. Values are the English enum names, whatever the app's language. It uses the invariant culture, UTF-8 with a BOM so Excel opens it correctly, and `,` as the separator.
- In service mode the app reads history over the pipe (new request op `history`, with an optional time range). It's open to any local user, like the UPS data itself. The app writes the CSV, so it lands where the user chooses.

## 3. Event actions

### Settings

`AppSettings.Actions` is a list of `EventAction`. In service mode it lives in the machine settings, so changing it needs an administrator, as other settings do. Each action has:

| Field | Meaning |
|---|---|
| `Name`, `Enabled` | |
| `Events` | one or more kinds from the table above |
| `Ups` | every UPS (default) or chosen ones |
| `DelaySeconds` | wait this long first. 0 = at once |
| `CancelIfCleared` | call off a waiting action if its event clears (default on). This gives "run the script after 2 minutes on battery" (#144). |
| `RunInTestMode` | whether it runs while test mode is on. Default: on for webhook and email, off for programs. When off, the log says what would have run. |
| `Type` | `Program`, `Webhook` or `Email`, with the fields below |

The Settings window gets an **Actions** page, with a list, an editor per type, and a **Test** button. Test fires the action with a `Test` event; in service mode it goes over the pipe and needs an administrator.

### Program

- **Fields:** path, arguments, working folder, time limit (default 5 min; the process is killed after it), and "wait for it" (only for `BeforeShutdown`, below).
- **How it runs:** started directly, without a shell. `.bat` and `.cmd` go through `cmd.exe /c` and `.ps1` through `powershell.exe -NoProfile -ExecutionPolicy Bypass -File`. There's no window, and the first 8 KB of output go to the log.
- **What it's told:** environment variables, like NUT's `NOTIFYTYPE` and `UPSNAME`:
  - `WINNUTNG_EVENT` and `WINNUTNG_UPS` (the title);
  - `WINNUTNG_UPS_ID` (`ups@host:port`) and `WINNUTNG_STATUS` (the raw `ups.status`);
  - `WINNUTNG_CHARGE`, `WINNUTNG_RUNTIME` and `WINNUTNG_TIME`;
  - `WINNUTNG_TEST` (`1` for test mode or the Test button).

  Arguments are passed as typed. Nothing from the UPS is put into them, so a server can't inject arguments.
- **One at a time:** if the same action is still running when its event comes again, the new run is skipped and logged.
- **Service mode:** the program runs as **SYSTEM in session 0**. It can't show anything on screen, and it reaches the network as the computer account. The documentation says this plainly.
- **Security (service mode):** a program run as SYSTEM must not be replaceable by a normal user, or any user could become SYSTEM. Before each run, the service checks the file and its folder. Only Administrators, SYSTEM or TrustedInstaller may own them or write to them, otherwise the service refuses to run it and logs why. The same check covers the script a `.bat`, `.cmd` or `.ps1` runs. The settings window gives the same warning when the action is saved.

### Pre-shutdown command (`BeforeShutdown`)

This is PowerChute's "command file". When the countdown ends, the engine runs every `BeforeShutdown` action, then carries out the power action:

- With "wait for it" on, the engine waits for the program to finish, up to its time limit (default 60 s, at most 10 min). Then it shuts down whatever happened.
- The countdown window shows "Running pre-shutdown commands…" while this happens.
- In test mode, actions with `RunInTestMode` run, then the shutdown is simulated as now.

This answers disc. #236 ("actions before shutdown, then shut down when ready") without letting a script block the shutdown for ever.

### Webhook

- **Fields:** URL, method (POST or GET), content type, body template and headers. It times out after 10 s and is tried 3 times in all, with a 5 s and then a 30 s wait.
- **Templates** use `{event}`, `{ups}`, `{ups_id}`, `{status}`, `{charge}`, `{runtime}`, `{time}`, `{message}` and `{test}`. Values are JSON-escaped when the content type is JSON. `{message}` is the same sentence the Activity list shows, in the language of the settings.
- **Presets** fill in the URL pattern and body for ntfy, Discord, Slack, Home Assistant, Gotify and plain JSON.
- **Secrets:** a webhook URL often contains its token (Discord, Home Assistant), and headers can carry one (`Authorization`). Both are stored encrypted, like the NUT password (DPAPI, machine scope in service mode). Over the pipe they show as "(stored)".
- `http://` is allowed, for LAN services, with a warning in the editor.

### Email

- **Fields:** server, port, security (STARTTLS, TLS or none), user name, password (stored like the NUT password), from, to (one or more), subject and body templates (the same placeholders).
- **Library (open decision 2):**
  - `System.Net.Mail.SmtpClient` needs no new dependency and handles port 587 with STARTTLS and port 25. Microsoft doesn't recommend it for new code, and it can't do implicit TLS on port 465.
  - MailKit handles everything, but it brings MimeKit and BouncyCastle into the single-file exe, several MB.
  - Proposed: `SmtpClient`, with 465 documented as unsupported. Most providers and every LAN relay accept 587.

### Order and failures

- Actions for one event start in parallel and don't wait for each other. The exception is `BeforeShutdown` with "wait for it".
- **A failure never affects the shutdown.** An action that fails, times out or is refused is logged with the reason and shown in the Activity list as a warning.
- Delayed actions waiting when WinNUT-ng stops are dropped. They don't survive a restart.

## 4. Pipe protocol

`ServiceProtocol.Version` becomes 2, and every change below is an addition:

- **`event` broadcast:** the event stream.
- **`history` request:** history records, open to any local user.
- **`testAction` request:** runs one action with the `Test` event. Administrators only.
- **Settings:** `ServiceSettings` gains `Actions`. Secret fields travel as the "(stored)" marker, and plaintext goes in the existing `passwords` dictionary, keyed by action id and field.

The app and the service are always installed together, so a version mismatch only happens during an upgrade. The existing check reports it.

## 5. Order of work

1. Event stream in the engine, with the app's Activity list built from it. No visible change.
2. Outage history: recording, the History window and CSV export.
3. Actions: the core (delay, clearing, test mode) and the program runner with its ACL check.
4. The pre-shutdown command.
5. Webhooks.
6. Email.
7. The Actions settings page, documentation (README sections) and strings in all 7 languages.

Each step has tests:
- Events and clearing run on `FakeUps` with a fake `TimeProvider`.
- History covers the crash-recovery path.
- The program runner runs a small `.cmd` that writes its environment to a file.
- Webhooks go to a local `HttpListener`, and email to a minimal fake SMTP server in `WinNutNg.Testing`.
- The ACL check runs on temporary folders.

The end-to-end check is the outage drill from beta.1 (FakeUpsd), plus a real `BeforeShutdown` script in the unattended shutdown test.

## As built

Where 3.0.0-beta.2 differs from the design above:

- **Secrets over the pipe** travel in their own `secrets` dictionary, keyed `{actionId}:{field}` (`webhook.url`, `webhook.headers`, `email.password`), beside the existing `passwords` dictionary rather than inside it.
- **Email security** is STARTTLS or none. There is no implicit-TLS choice, since `SmtpClient` can't do it; port 465 is rejected with a pointer to 587. A server certificate must be trusted by Windows.
- **Programs** also get `WINNUTNG_MESSAGE` (the Activity sentence, in the app's language; the service uses the machine's display language) and `WINNUTNG_DETAIL`. Webhooks and email have the matching `{detail}` placeholder.
- **The Test button** sends the action as edited, not as saved, so it can be tried before saving. The service fills in secrets still marked as stored from the saved action with the same id. A test waits at most 2 minutes, retries included.
- **Tests** use a fake `HttpMessageHandler` for webhooks rather than an `HttpListener`, so retries and timeouts run on fake time.

## Open decisions

1. **History storage:** JSON Lines (proposed) or SQLite.
2. **Email:** `SmtpClient` (proposed, no port 465), MailKit (bigger exe), or email left out of beta.2, since webhooks to ntfy or Home Assistant cover push alerts.
3. **Test mode defaults:** programs off, webhook and email on (proposed).
4. **Programs in service mode:** run as SYSTEM with the ACL check (proposed). Running as another account would need its password stored, so it isn't planned.
5. **History retention:** 5 years (proposed), or a setting.
