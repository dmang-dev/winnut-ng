# WinNUT-ng

<img src="docs/icon.png" alt="" width="96" align="right">

A Windows client for [Network UPS Tools](https://networkupstools.org/) (NUT). It watches one or more UPSes through a NUT server (`upsd`), shows their state, and shuts this computer down safely before the battery runs out.

WinNUT-ng is a rewrite of [WinNUT-Client](https://github.com/nutdotnet/WinNUT-Client) in C# on .NET 10 with a WPF Fluent interface. It keeps the 2.x features, can import 2.x settings, and adds the items listed below.

WinNUT-ng is an independent project. It isn't made or endorsed by the WinNUT-Client maintainers (nutdotnet) or by the Network UPS Tools project, and it isn't the official successor to WinNUT-Client. Please report problems with WinNUT-ng [here](https://github.com/dmang-dev/winnut-ng/issues), not to those projects.

> **Status:** 3.0.0, the first stable release. It is tested against a simulated `upsd` (see [Trying it without a UPS](#trying-it-without-a-ups)) and a real UPS, in tray mode and as a Windows service. Sleep and wake are covered by tests but haven't yet been tried on a computer that can sleep. Before you rely on it, run it in test mode against your own NUT server.

What changed in each release is in [CHANGELOG.md](CHANGELOG.md), and what comes next is in [ROADMAP.md](ROADMAP.md).

## What's new compared with WinNUT-Client 2.x

| | 2.x | WinNUT-ng |
|---|---|---|
| UPSes | One | Any number. Each one can be marked as powering this computer or as monitored only. |
| Encryption | None | STARTTLS, with optional certificate pinning (SHA-256) |
| Look | WinForms, fixed light theme | WPF Fluent with light/dark/system themes, per-monitor DPI, and a tray icon that shows charge and state |
| Shutdown triggers | Charge or runtime below a limit, forced shutdown (FSD) | The same, plus the UPS's own low-battery flag, a time-on-battery limit, and an optional fail-safe for when the server is lost during an outage. Each UPS can have its own limits and its own action. With several UPSes, shut down when any of them triggers, only when none can carry the computer (redundant power supplies), or when one of your named groups of UPSes can't. |
| Windows service | – | Optional. The service monitors and shuts down even when nobody is logged on; the app in each session shows its data and countdown. See [Service mode](#service-mode). |
| Test mode | – | The whole countdown runs but nothing is shut down. Use it to check your limits safely. |
| Event actions | – | Run a program, call a webhook (ntfy, Discord, Slack, Teams, Telegram, Pushover, Home Assistant, Gotify…), send an email, run a command on another machine over SSH or wake computers with Wake-on-LAN on a power failure, low battery and other events, optionally after a delay, and run a command just before shutting down. See [Event actions](#event-actions). |
| After an outage | – | Optionally asks the UPS to turn its output off and on again once mains is back, so a computer that shut down on battery starts again. See [Starting again when the power returns](#starting-again-when-the-power-returns). |
| Hyper-V guests | – | In service mode, saves or shuts down Hyper-V virtual machines before this computer goes down. See [Hyper-V guests](#hyper-v-guests). |
| Windows Event Log | – | Power, connection and shutdown events, and failed actions, also go to the Application log for monitoring tools. See [Windows Event Log](#windows-event-log). |
| Watts and charge | Hard-coded power factor and 12 V batteries | Measured watts when the UPS reports them, else estimated from its rated values. You can enter a UPS's rated watts, VA, power factor and battery voltages yourself when it reports them wrongly or not at all. See [Rated power and battery](#rated-power-and-battery). |
| History | – | A chart of charge, runtime, load and input voltage per UPS over the last day, week or month, with outages marked; an event log kept for a year; every outage with its length, lowest charge and runtime, and what happened to the computer; the energy each UPS delivered per day and month, with its cost; and each battery's age, a reminder to replace it, its tests and how fast it drains compared with earlier outages. The event log, outages and energy export to CSV. See [History](#history). |
| Settings | `user.config` (2.3) or the registry (2.2 and older) | `settings.json`, written atomically. Passwords are encrypted with DPAPI for your Windows account. 2.x settings are imported on first run. Export and import to move settings to another computer, with the passwords left out or encrypted with a passphrase. See [Moving settings to another computer](#moving-settings-to-another-computer). |
| Connection | Synchronous, can freeze the UI | Asynchronous, with timeouts and automatic reconnect (exponential backoff) |
| NUT `LOGIN` | – | Optional, so the NUT primary waits for this computer before it cuts power |
| MQTT and Prometheus | – | Publish each UPS and this computer's shutdown state to MQTT, with Home Assistant discovery, and serve Prometheus metrics named as nut_exporter names them. See [MQTT and Prometheus](#mqtt-and-prometheus). |
| Variables | List | Searchable list with descriptions from the server. Copy or export as CSV/TSV. |
| Logs | Single file | One file per day, deleted after a set number of days |
| Languages | en, de, fr, ru, uk, zh-CN, zh-TW | 25: English, Arabic, Chinese (Simplified and Traditional), Czech, Danish, Dutch, French, German, Hebrew, Hungarian, Indonesian, Italian, Japanese, Korean, Norwegian, Polish, Portuguese (Brazil), Russian, Spanish, Swedish, Thai, Turkish, Ukrainian and Vietnamese. Arabic and Hebrew read right to left. Languages a native speaker hasn't reviewed yet are marked as machine translations. |

## Requirements

- Windows 10 or 11 (x64 or ARM64)
- A NUT server you can reach over the network: a NAS, a Raspberry Pi, a Linux box, or a pfSense/OPNsense router running `upsd`

The release builds are self-contained, so you don't need to install .NET.

## Installing

Download from the [releases page](https://github.com/dmang-dev/winnut-ng/releases):

- **`WinNUT-ng-<version>-x64.msi`** (or `-arm64.msi`): installs for all users under Program Files and adds a Start menu shortcut. Upgrades replace older versions in place and keep the features you chose. On the **Custom Setup** page you can also pick **Windows service** (see [Service mode](#service-mode)).
- **`…-portable.zip`**: a single `WinNUT-ng.exe` that you can run from anywhere.

On first start, WinNUT-ng looks for WinNUT-Client 2.x settings (the 2.3 `user.config`, or the registry for 2.2 and older) and offers to import them. It imports the server, port, UPS name, credentials, shutdown limits and countdown, gauge ranges, and the start-up, tray and logging options.

### "Windows protected your PC"

The releases aren't code-signed, so the first time you run the MSI or the exe, Windows SmartScreen may block it with **Windows protected your PC**. To run it anyway, click **More info**, check that the file name is the one you downloaded, and click **Run anyway**.

To check that a download wasn't changed on its way to you, compare its SHA-256 hash with the one listed in the release notes. Run this in PowerShell in the folder you downloaded to, with the file name of your download and `<sha256>` replaced by its hash from the release notes:

```powershell
(Get-FileHash .\WinNUT-ng-<version>-x64.msi).Hash -eq '<sha256>'
```

`True` means the file is exactly what was published. If you get `False`, delete the file and download it again.

This catches a download that was damaged or swapped on its way to you. From 3.11.0 on, each release is also signed, which catches a release that someone else published; see the next section.

### Checking a release's signature

Each release from 3.11.0 on has two more files: `SHA256SUMS`, the SHA-256 of each of its files, and `SHA256SUMS.sig`, an SSH signature of that list. The key that signs it never goes to GitHub, so someone who took over the GitHub account could publish a release but couldn't sign it. WinNUT-ng checks the signature itself before it installs an update (see [Updating](#updating)).

To check a download by hand, put `SHA256SUMS` and `SHA256SUMS.sig` from the release, and [`release-signers`](src/WinNutNg.Core/Updates/release-signers) (the keys WinNUT-ng carries), in the folder with your download. Then run this in PowerShell (Windows 10 and 11 come with OpenSSH's `ssh-keygen`):

```powershell
cmd /c "ssh-keygen -Y verify -f release-signers -I winnut-ng -n winnut-ng-release -s SHA256SUMS.sig < SHA256SUMS"
```

It should print `Good "winnut-ng-release" signature for winnut-ng with ED25519 key SHA256:Ogg/axqTlABY/cSccpYMUPbPdlsq54e7lWNx046IjA8`. Then check that your file is in the signed list, which prints its line:

```powershell
Select-String (Get-FileHash .\WinNUT-ng-<version>-x64.msi).Hash .\SHA256SUMS
```

`release-signers` comes from the same GitHub account, so compare the key's fingerprint with the one above, or with an earlier copy of this README. It also holds a spare key, `SHA256:62hy9u4293I2bbOwkLlBdUIaCH2bn9hI0JfE7U8uo5Q`, kept offline for when the release key is lost or has to be replaced. A new key is added to `release-signers`, and released, before it signs anything.

### Updating

With **Settings → General → Check for new versions every day** on, WinNUT-ng asks GitHub once a day while it runs, and shows a banner when there is a newer release. **About**, in the **More** menu, offers it too, even after you dismiss the banner, or checks when you ask. **Update now** downloads the file for your kind of install and your computer (x64 or ARM64), checks the release's signature and the file's SHA-256 checksum, and installs it:

- **MSI:** runs the new installer with a progress bar. Windows asks for permission, part way through; the banner says so, and if the prompt isn't in front, look for it on the taskbar. The installer closes WinNUT-ng, upgrades it with the features you chose (the service too, if you installed it) and starts it again.
- **MSI with the service:** the service installs it, as it does its automatic updates, if your account is an administrator's. There is no permission prompt and no installer window: WinNUT-ng closes and starts again once the new version is in. A standard user's **Update now** works as above, with Windows asking for an administrator's password.
- **Portable:** puts the new `WinNUT-ng.exe` in place of the old one and restarts. If the exe is in a folder that needs administrator rights to change, download the zip and replace the file yourself.
- **Scoop or Chocolatey:** shows the command that updates it, `scoop update winnut-ng` or `choco upgrade winnut-ng`, and copies it to the clipboard, so that the package manager keeps track of the version.

WinNUT-ng doesn't update while a UPS is on battery or has lost its connection, or while a shutdown countdown is running.

In [service mode](#service-mode), an administrator can also turn on **Let the service install new versions every day at** (Settings → General) and pick an hour. At that hour the service looks for a new version and installs it without asking, which suits a computer nobody watches. If a UPS is on battery or out of touch, or a shutdown is pending, it tries again for two hours and otherwise waits for the next day. Windows Installer can't close programs in other users' sessions, so the service asks WinNUT-ng to close in every session first, and starts it there again once the new version is in. A stable version installs only stable releases; a pre-release also installs newer pre-releases. The service's log says what it did.

**Update now** and the service install a release only if it is [signed](#checking-a-releases-signature) with one of the keys WinNUT-ng carries, and the file matches both the signed SHA-256 and the one GitHub published. That catches a download that was damaged or swapped on its way to you, and also a release published by someone who has taken over the GitHub account, since the key never goes to GitHub. The file names in the signed list hold the version, so an older release can't pass for a newer one. A release without a valid signature isn't installed: WinNUT-ng says so, and you can download it from the release page and check it by hand. Versions before 3.11.0 can't check signatures; they check GitHub's SHA-256 only, which doesn't catch a release from a taken-over account.

The releases still aren't code-signed (Authenticode), so SmartScreen still warns about a new download.

## Using it

The first time WinNUT-ng starts without a UPS, it walks you through setting one up:

1. **The NUT server.** WinNUT-ng looks for NUT servers on your network: it tries port 3493 on this computer, on the gateway and DNS servers, and on every address of each local subnet (up to a /20; on a larger network, the /24 around this computer). Servers show up as they answer, with their version and UPSes. Pick one, or type the address. A server that refuses this computer is shown with the fix: on a Synology NAS, add this computer under **Control Panel → Hardware & Power → UPS → Permitted DiskStation Devices**. One that lists its UPSes only after a login, as a UniFi UPS does, says so.
2. **Login and UPS.** Logging in is optional for watching a UPS (Synology's user is `monuser` with the password `secret`). WinNUT-ng connects, lists the server's UPSes and checks the login. Synology names the UPS `ups`, and Asustor `asustor`.
3. **When to shut down:** the charge and runtime limits, shut down, hibernate or sleep, the countdown, and starting with Windows.

No server yet? The first step also offers the [demo](#demo-mode). To add more UPSes later, or to change anything else:

1. Open **Settings → UPSes**, enter the NUT server's host name and port (3493 by default), and click **Discover** to list the UPS names on that server. Then click **Test connection**.
2. Leave **This computer is powered by this UPS** on for the UPS that feeds this PC. Turn it off for UPSes you only want to watch.
3. Under **Shutdown**, set when to act (charge %, runtime, time on battery, low-battery flag, FSD) and what to do (shut down, sleep or hibernate). Turn on **Test mode**, pull the UPS plug, and watch the countdown. Turn test mode off when you're satisfied.

The shutdown logic, in short:

- Only UPSes marked as powering this computer can trigger anything.
- With several such UPSes, **Shutdown → Several UPSes** chooses between shutting down when *any* of them reaches its limits (the default) and only when *none* can carry the computer any longer, for a computer with redundant power supplies on separate UPSes. In the second mode, a countdown starts once at least one UPS has reached its limits and every other one has too, or can't be reached. A UPS that can't be reached holds the shutdown back for 30 seconds first, so a slow server isn't taken for a dead UPS. A UPS that reached its limits counts as down until it is back on mains, and an FSD counts only for its own UPS. The countdown is cancelled as soon as one UPS can carry the computer again.
- The third choice, **any of the groups below can no longer carry this computer**, is for mixed setups, such as "shut down when both A and B, or C, can no longer carry it". Put UPSes that back each other up in a named group (A and B); a UPS in no group (C) is a group of its own. A group works like the second mode on its own: it can carry the computer while any of its UPSes can. The computer shuts down as soon as one group can't, and the countdown is cancelled once every group behind it can again. A UPS is in one group at most.
- **A UPS can have its own action:** on the **UPSes** page, under **This computer is powered by this UPS**, choose **Action**, such as hibernate for one UPS while the default is to shut down. When several UPSes start the shutdown together, the most thorough action wins: shut down, then hibernate, then sleep.
- The limits under **Shutdown** are the defaults for every such UPS. A UPS can have its own instead: on the **UPSes** page, under **This computer is powered by this UPS**, tick **Use its own shutdown limits**. Its own limits start as a copy of the defaults.
- A limit is checked only while that UPS is on battery. Set a limit to 0 to turn it off.
- Charge and runtime that WinNUT-ng had to estimate, because the UPS doesn't report them, count only if you turn on **Also act on charge and runtime that WinNUT-ng estimated**.
- If mains power returns during the countdown, the countdown is cancelled. A forced shutdown (FSD) is the exception: it is cancelled only if the server clears the flag.
- An FSD flag that is already set, with the UPS on mains, when WinNUT-ng starts is treated as left over from an earlier event and ignored, unless the UPS goes on battery.
- **If the server is lost** (off by default): when the UPS was on battery and its server stops answering, or its data goes stale, for the time you set, WinNUT-ng starts a countdown. It is cancelled if the server answers again.
- The countdown window stays on top. **Postpone** adds the configured extension once. **Shut down now** (or **Sleep now** / **Hibernate now**) skips the rest of the countdown.
- If the computer goes to sleep during a countdown, the countdown pauses and goes on with the time it had left, but at least 30 seconds after waking (except for an FSD), so fresh readings can call it off. If the action was sleep or hibernate and the computer wakes while a UPS still calls for it, a new countdown starts.
- If this computer can't sleep or hibernate (hibernation is often turned off; `powercfg /a` lists what it can do), or Windows refuses when the time comes, WinNUT-ng shuts it down instead. **Settings** warns about this when you pick the action.
- **Cancel** appears for the limits you set yourself (charge, runtime, time on battery, server lost). After you cancel, those limits stay quiet for that UPS until mains power returns. The UPS's low-battery flag and FSD still apply, and they can't be cancelled.

**Scheduled shutdown and restart**, at the bottom of **Shutdown**: shut down, restart, hibernate or sleep at a set time on chosen days, in local time. A schedule gets the same countdown window, **Postpone**, **Cancel** and pre-shutdown actions as a power event, with its own countdown length (1 to 60 minutes). Cancel stops it for that day only, and mains power has no effect on it. If a power event calls for a shutdown during a scheduled countdown, the power event takes over. A schedule runs at most once a day, and only within two minutes of its time: one missed while the computer was off or asleep doesn't run late. Test mode applies to schedules too.

**When the NUT server shuts down first.** Many NAS boxes that act as the NUT server shut themselves down after a fixed time on battery, and cut the UPS's power when they do. Enter that time under **Settings → UPSes → The NUT server shuts down after … minutes**. While the UPS is on battery, the Battery card then shows about how long this computer and the server have left, and so does the tray tooltip ("PC 2:10 · server 3:40"). Settings warns when this computer could still be running when the server goes: when it has no time-on-battery limit (charge and runtime limits may come late on a fresh battery), or when that limit plus the countdown and postponement leaves less than a minute to spare, and says which limit would do. This computer's time left counts the first limit it will reach plus the countdown; the low-battery flag and FSD can't be foreseen.

### Starting again when the power returns

A computer that shuts down while its UPS still powers it never loses power, so the BIOS or UEFI setting "restore on AC power loss" never fires, and the computer stays off after the outage. To fix that, turn on **Start this computer again when the power returns** on the **UPSes** page, under **This computer is powered by this UPS**. As the last step before shutting down or hibernating for a power problem, WinNUT-ng then asks the UPS to turn its output off after a delay and back on once mains is back (NUT's `shutdown.return`):

- It needs a login on the **UPSes** page with `instcmds = shutdown.return` in `upsd.users`, and `actions = SET` to set the delay (`ups.delay.shutdown`). Where the UPS doesn't let the delay be changed, WinNUT-ng goes ahead only if the UPS's own delay is at least as long as yours.
- The delay (2 minutes by default, 30 s to 15 minutes) must be long enough for this computer to finish shutting down or hibernating.
- The BIOS or UEFI must be set to power on when power is restored ("Restore on AC power loss: Power On", or "Last state" for a computer that was on).
- **Everything else on that UPS loses power too** once the delay is over, even if mains returned in the meantime. Don't use it on a UPS that powers equipment that must stay on.
- Every UPS that powers this computer and has the option on is asked, since any one of them would keep the computer powered. Scheduled shutdowns and sleep don't ask.
- Whether each UPS agreed appears in Activity and the log, and as the events **UPS asked to restart this computer** and **UPS couldn't be asked to restart this computer**, which event actions can follow. If a UPS refuses, the computer still shuts down. In test mode, WinNUT-ng only logs that it would ask.

### Hyper-V guests

In service mode, **Shutdown → Hyper-V virtual machines** can save or shut down this computer's Hyper-V guests when the countdown has run out, alongside the **Just before shutting down** actions and before shutting down or hibernating (not before sleep). Hyper-V would stop them during the shutdown anyway, by each guest's automatic stop action, but by then the battery may be nearly empty; this starts sooner.

- **Save their state** (the default) or **Shut them down**. A guest without integration services can't be asked to shut down, so it is saved instead.
- **Only these guests:** names as Hyper-V Manager shows them, separated by commas. Empty means every running guest.
- WinNUT-ng waits up to the time limit (3 minutes by default, 30 s to 30 minutes), then goes on; Hyper-V handles any guest still running. Each guest's outcome appears in the log.
- It needs the service, which controls Hyper-V as an administrator through WMI (`root\virtualization\v2`). In tray mode the option is shown but turned off. Test mode only logs which guests it would stop.

### Rated power and battery

Many UPSes don't measure their output power, so WinNUT-ng estimates it from the load and the rated power. When the UPS reports no rated power, or a wrong one, enter it under **Settings → UPSes → Rated power and battery**:

- Watts come from, in this order: what the UPS measures (`output.realpower`, `ups.realpower`); load × your rated watts; load × your rated VA × power factor; load × the UPS's `ups.realpower.nominal`; load × its `ups.power.nominal` × power factor; and the rated input or output current × voltage. The details show which one was used.
- The power factor (watts ÷ VA) is 0.8 unless you set it. Many consumer UPSes are rated at 0.6, for example 1500 VA / 900 W.
- When the UPS doesn't report its charge, WinNUT-ng estimates it from the battery voltage, between your **empty** and **full** voltages. Without them it uses `battery.voltage.low` and `battery.voltage.high` if the UPS reports them, and otherwise guesses 11.6 V empty and 13.6 V full for each 12 V block. Your voltages also set the range of the battery voltage gauge.
- Enter numbers in your Windows number format (for example `0,95` in German).

### Status flags a UPS gets wrong

Some UPSes, or the drivers that read them, report flags that aren't true. An APC Back-UPS read through NUT for Windows 2.8.5's `winhid`, for one, says *replace battery* (`RB`) and `ALARM` with a new battery ([networkupstools/nut#3717](https://github.com/networkupstools/nut/issues/3717)). Under **Settings → UPSes → Status flags to ignore**, tick the flags that this UPS gets wrong:

- `RB`, `ALARM`, `OVER`, `BYPASS`, `CHRG` and `DISCHRG` can be ignored. `OL`, `OB`, `LB`, `FSD` and `CAL` can't: they decide whether the UPS is on battery and when to shut down.
- An ignored flag raises no event, so no notification, action or Event Log entry, and the battery page doesn't count it. The main window still shows it, as *Replace battery (ignored)*.
- MQTT, Prometheus, `--status` and a program's `WINNUTNG_STATUS` still carry `ups.status` as the UPS sent it.
- Ticking or unticking a flag doesn't report it as begun or ended.
- When a UPS says *No battery installed!* while its battery is charged, the main window points to this setting, and names `winhid` when the UPS is read through it.

### Event actions

**Settings → Actions** adds actions that run when something happens to a UPS: a power failure, power restored, low battery, battery needs replacing, overload, forced shutdown (FSD), connection lost or restored, the shutdown countdown starting or being cancelled, a battery test's result or a scheduled test that couldn't start, the battery reaching its replacement age, whether the UPS will [start this computer again](#starting-again-when-the-power-returns), and **Just before shutting down**. Each action can be limited to some UPSes, wait first (and be called off if the condition clears in the meantime, for example when power returns), and be turned off. **Test** runs the action now with a test event, as it is on the page, even before you save.

Test mode doesn't run programs unless you tick **Run it in test mode too**; webhooks and emails run in test mode by default, since they only inform. Wake-on-LAN and SSH commands don't, since they start or change real computers. In test mode, an action that doesn't run is listed in Activity as what would have run.

An action's success or failure appears in Activity and the log. A failed action never stops or delays a shutdown, except a **Just before shutting down** program with **Wait for it to finish**, which the shutdown waits for up to its time limit (at most 10 minutes).

**Program.** Enter the full path; `.bat`, `.cmd` and `.ps1` (run with Windows PowerShell, `-ExecutionPolicy Bypass`) work too. It runs without a window, is ended after its time limit (5 minutes by default), and its output goes to the log. Arguments are passed as typed. The event is in environment variables:

| Variable | Value |
|---|---|
| `WINNUTNG_EVENT` | `OnBattery`, `OnLine`, `LowBattery`, `ReplaceBattery`, `Overload`, `ForcedShutdown`, `ConnectionLost`, `ConnectionRestored`, `ShutdownStarting`, `ShutdownCancelled`, `BeforeShutdown`, `BatteryTestResult`, `BatteryTestNotStarted`, `BatteryAgeReached`, `PowerReturnRequested`, `PowerReturnNotRequested` or `Test` |
| `WINNUTNG_UPS`, `WINNUTNG_UPS_ID` | The UPS's display name, and `ups@host:port` |
| `WINNUTNG_STATUS` | The raw `ups.status`, such as `OB DISCHRG` |
| `WINNUTNG_CHARGE`, `WINNUTNG_RUNTIME` | Battery charge in %, runtime in seconds (empty if not reported) |
| `WINNUTNG_TIME` | When it happened, in UTC (ISO 8601) |
| `WINNUTNG_MESSAGE` | The sentence the Activity list shows, in your language |
| `WINNUTNG_DETAIL` | Extra detail, such as why a connection was lost |
| `WINNUTNG_TEST` | `1` for test mode or the Test button, otherwise `0` |
| `WINNUTNG_PRIORITY` | `1` for low battery, overload, a forced shutdown and the shutdown starting or about to happen, otherwise `0` |

**Webhook.** A POST or GET to a URL. **Start from** fills in the URL pattern, body and headers for ntfy, Discord, Slack, Microsoft Teams (a Workflows webhook, sent as an Adaptive Card), Telegram, Pushover, Home Assistant, Gotify or plain JSON; replace the parts in angle brackets, such as the bot token and chat id for Telegram. The URL, body and headers can use `{event}`, `{ups}`, `{ups_id}`, `{status}`, `{charge}`, `{runtime}`, `{time}`, `{detail}`, `{message}`, `{test}` and `{priority}` (as for `WINNUTNG_PRIORITY`), which are escaped for JSON in a JSON body. For services that number their priorities in their own way, `{priority:4:3}` writes the first value for the urgent events and the second for the others (any two values made of letters, digits, `.`, `+` and `-`). The presets use this so the urgent events can ring through quiet hours: Pushover sends `{priority}` (1 or 0), ntfy a `Priority: {priority:4:3}` header (high or default) and Gotify `{priority:8:5}`. An action made from an earlier preset keeps its body and headers; pick the preset again under **Start from** to get the new ones. Each try times out after 10 s; a failure is tried twice more, after 5 s and 30 s, unless the server refused it (a 4xx answer other than 408 and 429). The URL and headers are stored encrypted, since they often hold a token, and only the host name ever appears in the log. Pushover takes its app token and user key in the body, which is stored as typed, not encrypted.

**Email.** Sent through your mail server on port 587 with STARTTLS, or a relay on your network on port 25 without encryption. Leave the username empty for a relay that doesn't need a sign-in; the password is stored encrypted. The subject and message use the same placeholders. Limits of the built-in mail client:
- Port 465 (TLS from the first byte) isn't supported. Mail providers also offer port 587 with STARTTLS.
- With STARTTLS the server's certificate must be trusted by Windows, so a relay with a self-signed certificate has to use **None** on port 25.

**Wake-on-LAN.** Sends a magic packet to wake other computers, for example a server that WinNUT-ng's action or its own UPS shut down, once **Power restored** has lasted a few minutes (a new Wake-on-LAN action starts as that, after 5 minutes, and a power failure in the meantime calls it off). Enter one or more MAC addresses, in any common form (`AA:BB:CC:DD:EE:FF`, `aa-bb-cc-dd-ee-ff`, `aabb.ccdd.eeff`). Leave **Send to** empty to broadcast on every network this computer is on, or enter a broadcast address, host name or IP address, for example a subnet's broadcast address that a router forwards. Each packet goes out three times on UDP port 9 (or the port you set); nothing confirms that a computer woke up. The computer to wake must have Wake-on-LAN turned on in its BIOS or UEFI and network adapter.

**SSH command.** Runs a command on another machine, for example to shut down a NAS or a second computer on the same UPS when this computer's countdown starts (a new SSH action starts as **Shutdown countdown started**), so it shuts down while there is battery to spare. **Start from** fills in the command for Linux or a NAS (`sudo poweroff`), Synology DSM (`sudo synopoweroff`) or Windows with the OpenSSH server (`shutdown /s /f /t 0`).
- **Host key:** WinNUT-ng only connects to a server whose host key you have trusted. **Check host key** shows the key the server presents; compare it with the server's own (`ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub` on the server) and click **Trust this key**. If the key later changes, the action is refused and Activity shows both keys.
- **Login:** a private key (OpenSSH or PEM, optionally with a passphrase; **Load key file…** stores it encrypted with the settings, so the file isn't needed afterwards), or a password, which is also tried for keyboard-interactive logins. A key is safer.
- **The command** runs as that user, so `sudo` must not ask for a password for it (for example `winnut ALL=(root) NOPASSWD: /usr/sbin/poweroff` in `sudoers`). It can use the same placeholders as a webhook; their values keep only letters, digits, spaces and `. , : @ % + - _ /`, so a UPS name or a server's message can't change the command. The command's output and exit code go to the log; it is stopped after its time limit (60 s by default).
- WinNUT-ng uses its own SSH client ([SSH.NET](https://github.com/sshnet/SSH.NET)), not `ssh.exe`, so it works the same in the service, as SYSTEM.

**In service mode** the service runs the actions, so they also run when nobody is logged on:
- Programs run as **SYSTEM** in the background (session 0): they can't show anything on screen, and they reach the network as the computer account.
- Because of that, the service refuses a program, or a `.bat`/`.cmd`/`.ps1`, that anyone other than Administrators, SYSTEM or TrustedInstaller can change, or that sits in a folder they can change. Put scripts in a folder under `C:\Program Files\`, which only administrators can change. A new folder under `C:\ProgramData\` isn't enough: by default every user can add files to it. The settings page warns when a program would be refused.
- **Test** in service mode runs the action in the service, as SYSTEM, and needs administrator rights like the other service settings.

### History

**History** in the main window opens a window with five tabs:

- **Chart:** charge, runtime, load and input voltage of one UPS over the last 24 hours, 7 days or 30 days, with the time on battery shaded and gaps left where nothing was recorded. Drag across the chart to zoom into that stretch (down to 5 minutes); double-click or **Show the whole range** zooms out. Hover to read the values at a moment; the summary counts the outages and the time on battery. WinNUT-ng records the readings every minute while connected, and every 10 seconds on battery, and keeps them for 35 days, up to 100 MB.
- **Event log:** power, connection and shutdown events, and what event actions did, kept across restarts for a year (up to 20 MB). Filter by UPS, period, type and text, and **Export…** what is shown to CSV. **Show all** beside Recent events, and **⋯ → Event log**, open it.
- **Outages:** see below.
- **Energy:** how many kWh each UPS delivered per day (the last 31) or per month (the last 24), or all UPSes together, with totals for the last 30 days and 12 months. WinNUT-ng adds up the watts from each reading to the next while it has readings, so time without them isn't counted. Days marked * are partly estimated from the load and the rated power, because the UPS doesn't report its watts. With a price per kWh under **Settings → Display**, the table shows the cost too. **Export…** saves every day to CSV. The days are kept for two years.
- **Battery:** for each UPS, the battery's age, the replacement reminder, the last battery test, and how fast the charge fell in outages. See [Battery health](#battery-health).

In service mode the service records the chart's readings, the event log and the energy, so they cover the time nobody was logged on.

**⋯ → Outage history** (or the **Outages** tab) lists every time a UPS ran on battery: when it started and ended, how long it lasted, the lowest charge and runtime, whether a countdown started, and whether the computer was shut down. Filter by UPS and length, see totals for the last 30 days and 12 months, and **Export…** to CSV, which also has the charge at both ends of the outage, the average load and how fast the charge fell. The history is kept for 5 years. In service mode the service records it, so it covers the time nobody was logged on.

#### Battery health

- **Age:** from the date under **Settings → UPSes → Battery installed**, or else the date the UPS reports (`battery.date`, or `battery.mfr.date`, when the battery was made; a `battery.date` earlier than that, or than the UPS itself, such as APC's unset 2001/09/25, is ignored). Enter the date when you change the battery, as most UPSes don't update theirs.
- **Reminder:** **Remind me to replace it** after 2 to 10 years. Once the battery reaches that age, Recent events and a notification say so, then again every 30 days until you enter a new date; actions can run on **Battery reached its replacement age**. Lead-acid UPS batteries usually last 3 to 5 years. The UPS's own replace-battery flag raises its event once while it stays on, not again after every reconnect or restart.
- **Tests:** every battery test result of the last year, scheduled or not, and tests that couldn't start.
- **How it drains:** an outage of at least 3 minutes that starts from at least 80 % and loses at least 3 points of charge is compared with the earliest such outage a month or more before, at a similar load: "the charge fell 1.2 % a minute then and 1.9 % a minute now, 58 % faster". It is a sign, not proof: the load is never quite the same, and only a charge the UPS reports counts, not one estimated from the battery voltage.

### Commands and battery tests

**Commands** in the main window lists the UPS's instant commands, the ones most people want first: battery tests, the beeper, calibration. **Run** sends one. Commands that turn off the power (`load.off`, `shutdown.*` and so on) or run the battery down (a deep test, calibration) are marked, and ask before they run. A command that takes a delay, such as `load.off.delay`, has a box for the seconds.

In **Variables**, the variables the UPS lets clients change have a pencil button (or double-click the row). The dialog offers the values the UPS accepts, or says which range or length it takes, and checks the new value before sending it.

The NUT server runs a command, or changes a value, only for a user in `upsd.users` that is allowed to:

```
[winnut]
    password = choose-one
    upsmon secondary
    instcmds = test.battery.start.quick test.battery.start beeper.mute
    actions = SET
```

`instcmds = ALL` allows every command. WinNUT-ng uses the UPS's login from Settings. When there is none, or the server refuses it, it asks for one, and keeps that login in memory only, until WinNUT-ng closes. The server doesn't say whether a refused login has the wrong password or lacks the permission, so WinNUT-ng names the `upsd.users` line it needs. With NUT 2.8.0 or later, WinNUT-ng waits up to 15 seconds for the driver to say whether the command worked; older servers only confirm that they passed it on.

**Scheduled battery test.** Under **Settings → UPSes**, **Battery test** runs a quick battery test every week, two weeks, month or three months, at the hour you pick. It starts only while the UPS is on mains with at least 90 % charge, isn't already testing or calibrating, and no shutdown is pending. Until then it checks again every few minutes within that hour, and otherwise the next day; a test the server refused is also tried again the next day. It uses the UPS's login from Settings, which needs `instcmds = test.battery.start.quick` (or `test.battery.start`, for UPSes without a quick test). The result appears in Recent events, and an action can send it: **Battery test finished** and **Scheduled battery test couldn't start** are among the events under **Settings → Actions**. In service mode the service runs the test, so it runs when nobody is logged on.

**In service mode** every user can list the commands and the changeable variables. Running a command or changing a value with the service's stored login needs administrator rights; anyone can when they type a login.

### MQTT and Prometheus

**Settings → Integrations** reports the UPSes, and what this computer is doing about the power, to other systems. Both are off by default. In tray mode they run while WinNUT-ng runs; in service mode the service runs them, so they go on reporting with nobody logged on.

**MQTT.** WinNUT-ng publishes to a broker (MQTT 3.1.1, optionally over TLS and with a login; the password is encrypted like the UPS passwords). All messages are retained, so a new subscriber gets the latest at once. With the default prefix and a computer named DESKTOP:

| Topic | Payload |
|---|---|
| `winnut-ng/desktop/status` | `online`, or `offline` when WinNUT-ng stops or drops off (the broker's last will) |
| `winnut-ng/desktop/computer` | This computer's shutdown state, as JSON: `state` (`idle`, `countdown`, `shutting_down`, or `simulated` in test mode), `action`, `ups`, `trigger`, `seconds_left`, `deadline` |
| `winnut-ng/desktop/ups/<ups>` | One UPS's values, as JSON: `connected`, `status`, `on_battery`, `low_battery`, `charge`, `runtime` (seconds), `load`, `power` (W), the voltages and frequency, the times left on battery in seconds (`computer_time_left`, `server_time_left`), and `energy`, the kWh counted so far. Unknown values are `null`. |

A UPS's values go out at most every 10 seconds (adjustable), but a change of power, connection or shutdown state goes out at once. With **Home Assistant discovery** on, a device appears for this computer (shutdown state and time) and one for each UPS, with a sensor for each value it reports; its **Energy** sensor is a growing total that Home Assistant's Energy dashboard accepts. Renaming a UPS keeps its entities, and removing it removes them. **Test connection** tries the broker with the settings as they are on the page.

**Prometheus.** `http://localhost:9199/metrics` serves the values in the Prometheus text format. They carry the names [nut_exporter](https://github.com/DRuggeri/nut_exporter) uses, on its port and also at its path `/ups_metrics`, so its scrape jobs and Grafana dashboards work as they are: every numeric NUT variable as `network_ups_tools_<variable>` (`network_ups_tools_battery_charge`), `network_ups_tools_ups_status{flag="OB"}` and `network_ups_tools_device_info`, each labelled with `ups`, `server` and `name`. WinNUT-ng adds its own: `winnutng_shutdown_state{state}`, `winnutng_shutdown_seconds_left`, `winnutng_ups_connected`, `winnutng_ups_power_watts{method="measured"|"estimated"}`, `winnutng_ups_on_battery_seconds`, the times left, and the counter `winnutng_ups_energy_joules_total`. It listens on this computer only unless **Let other computers read them** is on; then Windows Firewall must also allow the port.

**Status as JSON.** `http://localhost:9199/status.json` serves the same status as [`--status --json`](#command-line): each UPS's values and this computer's shutdown state, as in the MQTT payloads.

### Credentials and `LOGIN`

Read-only monitoring usually works without a username. To have the NUT primary wait for this computer during a forced shutdown, add a user in `upsd.users` with `upsmon secondary`, enter it in WinNUT-ng, and turn on **Register with the server as a powered client (LOGIN)**.

Passwords, webhook URLs and headers and email passwords are encrypted with DPAPI for your Windows account (for the computer in service mode), so a `settings.json` copied to another account or computer loads without them. WinNUT-ng then says so: the UPS keeps being monitored without logging in, and the settings page asks for each one again. To take them along, export the settings with a passphrase instead.

### Moving settings to another computer

**Settings → General → Export settings…** saves everything in the Settings window to a `.winnut-ng.json` file: UPSes, limits, actions, display and general settings. Passwords, webhook URLs and headers and email passwords are left out, unless you choose to include them encrypted with a passphrase (at least 8 characters, AES-256-GCM). Keep the passphrase: without it the secrets in the file can't be recovered.

**Import settings…** loads such a file into the Settings window, replacing what's there. Nothing changes until you press **Save**, so you can review it first. Enter the passphrase to import the secrets too, or skip them and type them in. In service mode the service encrypts the secrets it keeps, and both need administrator rights.

### Setting up many computers

Set up one computer, export its settings, then import the file on the others without opening a window:

```powershell
WinNUT-ng.exe --import "settings.winnut-ng.json" --passphrase-file "passphrase.txt"
```

This replaces the settings of the user who runs it, in tray mode. Close WinNUT-ng first. Without a passphrase the file's passwords are left out; the passphrase can also come from the `WINNUTNG_PASSPHRASE` environment variable, or `--passphrase`, which other programs on the computer can see while it runs.

With `--machine`, from an elevated prompt, the file becomes the computer's settings in `%ProgramData%\WinNUT-ng\settings.json`. With the service installed, the service uses them (it is restarted if it runs). Without it, each user who starts WinNUT-ng for the first time on that computer starts with them. The file is then readable by every user, and the passwords in it are encrypted for the computer, so every account on it could read them too.

The MSI does the same as it installs:

```powershell
msiexec /i WinNUT-ng-<version>-x64.msi /qn SERVICE=1 SETTINGSFILE="\\server\share\settings.winnut-ng.json" SETTINGSPASSPHRASE="…"
```

The import runs as SYSTEM after the service is registered and before it starts, and a file that can't be imported fails the install. `SETTINGSPASSPHRASE` is kept out of the installer's log.

The command prints what it did to the console it was started from, and its exit code says how it went:

| Code | Meaning |
|---|---|
| 0 | Imported |
| 1 | The file couldn't be read or isn't a WinNUT-ng settings file |
| 2 | Wrong passphrase |
| 3 | Not possible here: WinNUT-ng is running, or the service holds the settings (use `--machine`) |
| 4 | `--machine` needs an administrator |

### Encryption

Turn on **Encrypt the connection (STARTTLS)** when `upsd` has `CERTFILE` configured. If the server uses a self-signed certificate, click **Test connection** and then **Trust this certificate**. This pins its SHA-256 fingerprint, and connections to a server that presents any other certificate are refused.

### Service mode

Without the service, WinNUT-ng runs as a tray app for the user who is logged on, and it can only shut the computer down while that user is logged on. With the **Windows service** feature from the MSI:

- The `WinNUT-ng` service (`WinNUT-ng.Service.exe`, LocalSystem, automatic delayed start) does the monitoring, the shutdown decisions and the power action, whether or not anyone is logged on. It waits for valid data from the server before deciding anything.
- The app starts at logon for every user and connects to the service. Every session shows the same data and the same countdown. Anyone logged on can postpone a countdown, or cancel one triggered by the limits you set; low battery and FSD can't be cancelled.
- The service's settings (UPSes, shutdown, actions, logging) are machine-wide. **Settings** asks for administrator rights to change them. The first time, it offers the UPSes you had set up in the tray app. Theme, language and notifications stay per user.

To install the service without the setup wizard:

```powershell
msiexec /i WinNUT-ng-<version>-x64.msi SERVICE=1
```

To remove the service later, run the MSI again (or **Change** in Installed apps), choose **Change**, and turn the feature off. The app then goes back to tray mode, using the settings it had before.

### Windows Event Log

WinNUT-ng also writes power, connection and shutdown events, the power action, and event actions that failed or were refused, to the Windows **Application** log under the source **WinNUT-ng**, in English, for monitoring tools that read the event log. Turn it off under **Settings → General → Logging**. The event ID says what happened:

| Event IDs | What |
|---|---|
| 1000–1099 | A UPS event: 1000 `OnBattery`, 1001 `OnLine`, 1002 `LowBattery`, 1003 `ReplaceBattery`, 1004 `Overload`, 1005 `ForcedShutdown`, 1006 `ConnectionLost`, 1007 `ConnectionRestored`, 1008 `ShutdownStarting`, 1009 `ShutdownCancelled`, 1010 `BeforeShutdown`, 1012 battery test started, 1013 `BatteryTestNotStarted`, 1014 `BatteryTestResult`, 1015 `BatteryAgeReached`, 1016 `PowerReturnRequested`, 1017 `PowerReturnNotRequested` |
| 2000–2099 | The power action: 2000 waiting for pre-shutdown programs, 2001 test mode (it would have run), 2002 running now, 2003 failed, 2004 shutting down instead of sleeping or hibernating |
| 3000–3099 | An event action that failed (3001) or was refused (3002) |

Power failures, shutdowns and connection losses are warnings; low battery, overload, FSD, failures and a UPS that can't restart the computer are errors. The installer registers the source, which needs administrator rights, so a portable copy (or one run with `WINNUTNG_HOME`) writes to its log files only. In service mode the service writes the entries.

### Files

| What | Where |
|---|---|
| Settings | `%APPDATA%\WinNUT-ng\settings.json` |
| Logs | `%LOCALAPPDATA%\WinNUT-ng\logs\` |
| Outage history | `history.jsonl` beside the settings (in `%APPDATA%\WinNUT-ng\`, or the service's folder in service mode) |
| Event log and chart readings | `events.jsonl` and `samples\<UPS>\<day>.csv`, beside the outage history |
| When each schedule last ran | `schedules.json`, beside the outage history |
| Energy per day, and when battery reminders were given | `energy.json` and `battery-reminders.json`, beside the outage history |
| Service settings, history and logs (service mode) | `%ProgramData%\WinNUT-ng\`, readable by Administrators and SYSTEM only. Passwords, webhook URLs and headers and email passwords are encrypted with DPAPI for the machine. |

Set the environment variable `WINNUTNG_HOME` to a folder to keep both settings and logs there instead. This is useful for a portable copy or for testing.

### Command line

| Option | Effect |
|---|---|
| `--minimized` | Start in the tray without showing the window. |
| `--autostart` | Used by the "Start with Windows" entries. Same as `--minimized`. |
| `--service` | Run as the Windows service. Only the Service Control Manager should use this. |
| `--service-settings` | Open only the service's settings window. The app starts itself this way, elevated, from **Settings** in service mode. |
| `--service-console` | Run the service's work in a normal process, for development. With `WINNUTNG_PIPE` set (to the same name for the app), the app connects to it instead of an installed service. |
| `--demo` | [Demo mode](#demo-mode): a simulated UPS, apart from your settings. |
| `--import file` | Import a settings export without opening a window. See [Setting up many computers](#setting-up-many-computers). |
| `--status [--json]` | Print each UPS's state and what this computer is doing about the power, as text or, with `--json`, as JSON, from the running service or tray app. For scripts and monitoring: the exit code is `0` on mains, `1` on battery, `2` when a shutdown is under way or a battery is low, `3` when a UPS isn't connected (or none is set up), and `4` when WinNUT-ng isn't running. It reads the UPSes that power this computer, or all of them if none does. |

Starting WinNUT-ng a second time brings the running copy to the front, unless it was started with `--autostart`.

## Building

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
dotnet build WinNutNg.slnx
```

```powershell
dotnet test WinNutNg.slnx
```

```powershell
dotnet run --project src/WinNutNg.App
```

To build a release and the MSI:

```powershell
dotnet publish src/WinNutNg.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o artifacts/publish/win-x64
```

```powershell
dotnet build installer -c Release -p:Platform=x64
```

The MSI ends up in `installer/bin/x64/Release/`. CI ([.github/workflows/ci.yml](.github/workflows/ci.yml)) builds and tests every push. For a `v*` tag it also produces x64 and ARM64 MSIs and portable zips, and attaches them to a draft GitHub release.

### Publishing NutSharp

The protocol library is published to nuget.org on its own, with its own version, by the manual **Publish NutSharp** workflow ([.github/workflows/publish-nutsharp.yml](.github/workflows/publish-nutsharp.yml)):

1. Raise `<Version>` in [src/NutSharp/NutSharp.csproj](src/NutSharp/NutSharp.csproj) as semantic versioning asks (a breaking API change raises the major version), and add the version to the [package readme](src/NutSharp/README.md#versions).
2. Once, the first time: create an API key on nuget.org with **Push new packages and package versions** for `NutSharp`, and save it as the `NUGET_API_KEY` secret (Settings → Secrets and variables → Actions, or as a secret of the `nuget` environment, which can also require a reviewer).
3. **Actions → Publish NutSharp → Run workflow**, and type the version. It refuses a version that doesn't match the project file, tests the library, packs it, and pushes the package and its symbols. The packages are also kept as a workflow artifact.

## Trying it without a UPS

### Demo mode

`WinNUT-ng.exe --demo`, or the link on the first step of the setup, starts WinNUT-ng with a simulated UPS. Every four minutes it loses power for 100 seconds: the battery drains to the default 30 % limit in 40 seconds, the countdown runs, and the power comes back and the battery recharges. Test mode is always on, so the computer is never shut down or put to sleep.

The demo serves its UPS from a small NUT server inside WinNUT-ng, on 127.0.0.1 only. It keeps its settings, history and logs in `%TEMP%\WinNUT-ng-demo`, which starts empty each time, and it runs beside your normal WinNUT-ng without touching its settings or the service.

### FakeUpsd

`tools/FakeUpsd` is a small simulated `upsd` with two UPSes: `ups` (an APC Back-UPS) and `rack` (an Eaton 5P).

```powershell
dotnet run --project tools/FakeUpsd -- --port 3493 --outage-after 20 --restore-after 90 --drain 2
```

In WinNUT-ng, add a UPS with host `127.0.0.1` and UPS name `ups` (and `rack` for a second one). `--outage-after` and `--restore-after` cut and restore the power of both. While FakeUpsd runs, you can type these commands into its console. They go to `ups` unless they start with a UPS name, as in `rack ob`:

| Command | Effect |
|---|---|
| `ob` / `ol` | Switch to battery / back to mains |
| `lb` | Raise the low-battery flag |
| `fsd` | Send a forced shutdown |
| `charge 25`, `load 60` | Set the battery charge or the load |
| `stale` / `fresh` | Simulate the driver losing and regaining the UPS |
| `drop` | Drop all client connections |
| `quit` | Stop the server |

Other options:
- `--user mon --password secret` requires credentials.
- `--tls` serves STARTTLS with a throwaway certificate whose fingerprint is printed at startup.
- `--script file` runs commands at set times, for a repeatable drill. Each line is the seconds since start, then a command, such as `30 rack ob`; `#` starts a comment.
- `--mqtt 1883` also runs a small MQTT broker on that port and prints every message WinNUT-ng publishes to it: point **Settings → Integrations** at `127.0.0.1` to watch.

To keep your own settings out of the way while testing:

```powershell
$env:WINNUTNG_HOME = "$env:TEMP\winnut-ng-test"; dotnet run --project src/WinNutNg.App
```

## Project layout

| Path | Contents |
|---|---|
| `src/NutSharp` | Async NUT protocol client, also packaged on its own as [NutSharp](src/NutSharp/README.md) (`net8.0` and `net10.0`, no dependencies, no Windows-only code): commands, quoting, error codes, STARTTLS |
| `src/WinNutNg.Core` | Monitoring loop and reconnect, snapshots and power estimates, event detection, shutdown policy and countdown, the engine that runs them, the service pipe (server and client), settings, 2.x import, power actions, event actions (SSH through SSH.NET), Hyper-V through WMI |
| `src/WinNutNg.Service` | The Windows service host: machine-wide settings, the locked-down data folder, and the pipe the apps connect to. Runs inside `WinNUT-ng.exe --service`. |
| `src/WinNutNg.App` | WPF app (MVVM with CommunityToolkit.Mvvm): windows, gauges, tray icon, notifications, localisation |
| `tests/` | xUnit tests for the protocol client and the core logic, run against an in-process fake NUT server |
| `tools/FakeUpsd` | The simulated `upsd` described above |
| `tools/make_icon.py` | Draws the app icon (`src/WinNutNg.App/Assets/WinNutNg.ico` and `docs/icon.png`); needs Pillow |
| `installer/` | WiX v5 MSI project |
| `packaging/` | WinGet, Scoop and Chocolatey package templates; `python tools/make_packages.py <version>` fills them in from a published release (`--bucket` also updates `bucket/`, the Scoop bucket in this repo) |

## Translations

[![Translation status](https://hosted.weblate.org/widget/winnut-ng/svg-badge.svg)](https://hosted.weblate.org/engage/winnut-ng/)

To translate WinNUT-ng, or to fix a translation, use [Hosted Weblate](https://hosted.weblate.org/engage/winnut-ng/), which hosts WinNUT-ng's translations for free as a libre project. Weblate sends the changes here as pull requests. The rest of this section is for editing the files directly.

UI text is in `src/WinNutNg.App/Translations/strings.<culture>.json`, where `strings.en.json` is English. The app embeds these files and reads them as they are; there is nothing to generate. To add or fix a string:

1. Edit the JSON files. Every language needs the same keys and the same `{0}` placeholders. A string a translation lacks or leaves empty is shown in English. Write whole sentences: a string never has another translated string inserted into it, and counts are written as "Outages: {0}" so that they need no plural.
2. If a string has placeholders or could be read more than one way, say what it means in `context.json`. Translators see these comments.
3. Run the tests (`dotnet test`). `TranslationTests` checks every file against English: no unknown keys, the same placeholders, a `Language_Name`, a real culture name. CI runs them too.

To add a language, copy `strings.en.json` to `strings.<culture>.json`, translate it, including `Language_Name` (the language's own name, as the language picker shows it), and add the culture to `SatelliteResourceLanguages` in `src/WinNutNg.App/WinNutNg.App.csproj`. Use the neutral culture (`es`, not `es-ES`; `zh-Hans` and `zh-Hant` for Chinese), so that Windows set to any country's variant finds it. Only Brazilian Portuguese (`pt-BR`) names a country, since it differs from Portugal's.

New translations start as machine drafts, and the language picker marks them "machine translation, not reviewed yet". Once a native speaker has gone through one, add its culture to `reviewed` in `Translations/languages.json`.

The files are in Weblate's "JSON file" format (component [`winnut-ng`](https://hosted.weblate.org/projects/winnut-ng/winnut-ng/): file mask `src/WinNutNg.App/Translations/strings.*.json`, base file `strings.en.json`). Weblate can't read comments from them, so after changing `context.json`, run `python tools/weblate_context.py https://hosted.weblate.org winnut-ng winnut-ng` with your Weblate API token in `WEBLATE_TOKEN` to copy the comments to Weblate.

To check that longer text fits, set `"language": "qps-ploc"` in a test `settings.json` (see [Trying it without a UPS](#trying-it-without-a-ups)) and run a Debug build. It shows every string accented, 40 % longer and in brackets, so text that is cut off or not translated stands out.

## License

GPL-3.0-or-later, like the original WinNUT and WinNUT-Client. See [LICENSE.txt](LICENSE.txt).
