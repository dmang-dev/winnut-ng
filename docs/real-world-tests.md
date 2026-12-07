# Real-world test checklist

What WinNUT-ng 3.3 to 3.10 still needs to see outside the lab. Every release so far was tried in the app against FakeUpsd and a real upsd 2.8.5, but not with a real UPS cutting power, an installed service over days, or the real services it talks to. This list is the [After 3.7.0](../ROADMAP.md#after-370-real-world-tests-and-what-else-is-open) section of the roadmap, turned into steps, plus 3.10.

Work top to bottom: each part builds on the one before. Parts 1 to 4 need only this computer and its UPS; the later parts need something else (a NAS, Hyper-V, an account), and you can skip any you don't have.

**Keep Test mode on** (Settings → Shutdown → *Test mode: go through the countdown but never actually shut down*) except where a step says to turn it off. In test mode the countdown runs and everything is logged, but nothing shuts down, and SSH and Wake-on-LAN actions don't run.

When something is off, note the step, and keep:
- the service's log for that day, `%ProgramData%\WinNUT-ng\logs\` (needs an administrator to open), or `%LOCALAPPDATA%\WinNUT-ng\logs\` for the app;
- a screenshot of what you saw;
- for the event log, the output of the command in step 2.1.

## 0. Before you start

- [ ] Note the version in **⋯ → About** (3.6.0 here when this list was written) and that the service runs: `Get-Service WinNUT-ng` shows *Running*.
- [ ] Copy the service's settings, as an administrator, so you can go back:
  ```powershell
  Copy-Item "$env:ProgramData\WinNUT-ng\settings.json" "$env:USERPROFILE\Desktop\winnut-settings-backup.json"
  ```
- [ ] Have a way to pull the UPS's mains plug safely (or switch off its wall socket) for a minute or two.
- If the NUT server is NUT for Windows 2.8.5 reading the UPS through `winhid` (`upsc <ups> driver.version.usb` says *winhid*): that backend is read-only there, so commands don't reach the UPS and parts 4 and 6 can't pass. NUT's master adds writes; wait for 2.8.6.

## 1. The service updates itself (3.2.0, still open)

Covers the parts of the service's automatic install that were never seen, then brings this computer to 3.10.0-rc.1, which the rest of the list needs. The service installs only full releases by itself, so it goes from 3.6.0 to 3.9.0, and **Update now** takes it to the release candidate.

- [ ] Settings → General: **Let the service install new versions every day at** and pick the next full hour. Save (Windows asks for administrator rights).
- [ ] If another user can log on here, log them on too (fast user switching), with WinNUT-ng running in their session.
- [ ] Optional, the hold-back: a few minutes before that hour, pull the UPS's plug and keep it out until a few minutes past the hour. The service should **not** install while on battery. Plug it back in; it should install within the next two hours.
- [ ] After the hour: **About** shows 3.9.0, the service runs, and WinNUT-ng closed and came back by itself **in every logged-on session**.
- [ ] As an administrator, open the service's log for today in `%ProgramData%\WinNUT-ng\logs\` and find the lines about the update: found, downloaded, checksum checked, installed (and, with the hold-back, *waiting because a UPS is on battery*). Keep that excerpt; the roadmap asks for it.
- [ ] Turn **Let the service install new versions** off again if you don't want it. (Running a release candidate, the service would also install the next release candidate.)
- [ ] Settings → General: tick **Include pre-releases**. (Up to 3.10.0-rc.1, in service mode the app in the tray loses that tick when it checks for updates or closes; on those versions install the next release candidate's MSI from its release page instead, and check this step again from rc.2 on.) **⋯ → About → Update now**: it offers the newest release candidate, downloads it, checks its checksum and runs the installer (Windows asks for permission). Afterwards **About** shows that version and the service still runs.

If the service installs nothing by the hour, note it and use **Update now** for both steps.

## 2. Event Log and status for scripts (3.9, 3.10)

### 2.1 Windows Event Log
- [ ] Pull the UPS's plug for about a minute, then plug it back in.
- [ ] Event Viewer → Windows Logs → **Application**, source **WinNUT-ng**: event **1000** (on battery, a warning) and **1001** (power restored). Or, in PowerShell:
  ```powershell
  Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'WinNUT-ng' } -MaxEvents 20 | Format-Table TimeCreated, Id, LevelDisplayName, Message -Wrap
  ```
- [ ] The messages are readable English, not "The description for Event ID … cannot be found" (that would mean the MSI didn't register the source properly).

### 2.2 `--status`
WinNUT-ng.exe is a window program, so PowerShell doesn't wait for it by itself:
```powershell
$p = Start-Process "C:\Program Files\WinNUT-ng\WinNUT-ng.exe" -ArgumentList '--status' -Wait -NoNewWindow -PassThru; "exit code $($p.ExitCode)"
```
- [ ] On mains: one line per UPS, *This computer: nothing to do*, exit code **0**.
- [ ] With the plug out: *on battery*, exit code **1**. Plug it back in.
- [ ] `--status --json` (add it to `-ArgumentList '--status','--json'`) prints one line of JSON.
- [ ] From a second, non-administrator account: the same answer (the service's status is readable by every local user).

## 3. A real outage, in test mode (3.5, 3.7, 3.8)

Set it up once, then one longer outage covers several releases.

- [ ] Settings → Shutdown: a limit that a few minutes on battery reaches, for example **time on battery 2 minutes**, and **Test mode** on.
- [ ] Settings → Actions: a **Webhook** or **Email** action on **Power failure** and **Shutdown countdown started**, so you can see actions running from the service (optional).
- [ ] Pull the plug and leave it out for at least **4 minutes**, so the countdown starts and runs out, then plug it back in.
- [ ] The countdown window appears in your session, ends with *Test mode: the computer would shut down now*, and Activity lists the actions that ran. Event Log: **1008** (countdown) and **2001** (test mode).
- [ ] **History → Chart:** the outage is shaded, with readings every 10 seconds during it. Drag across it to zoom in (3.10), double-click to zoom out.
- [ ] **History → Event log** and **Outages:** the outage is there, with the charge at both ends and the average load.
- [ ] **History → Energy:** today has a kWh figure (marked * if your UPS doesn't report watts).
- [ ] **History → Battery:** the battery's age (enter the date it was fitted under Settings → UPSes if the UPS doesn't report one). A comparison appears only once there are two outages of at least 3 minutes, 30 days apart; note what it says when it does.
- [ ] Log off, pull the plug again for a minute with nobody logged on, log back on: the chart and event log show that outage too (the service recorded it).

## 4. UPS commands and the battery test (3.4)

Needs a login in `upsd.users` on the NUT server with `instcmds = test.battery.start.quick` (or `ALL`) and `actions = SET`, entered under Settings → UPSes.

- [ ] **Commands** → *test.battery.start.quick* → **Run**: the UPS starts its test (it may click over to battery for a few seconds). After it, **History → Battery** and the event log show the result.
- [ ] As a non-administrator user: **Commands** lists the commands; running one asks for a login, or for administrator rights to use the stored one.
- [ ] **Variables:** a changeable value has a pencil; change something harmless, such as `ups.delay.start`, and change it back.
- [ ] Settings → UPSes → **Battery test**: *Every week* at the next full hour. At that hour the test runs by itself (only on mains, with at least 90 % charge). Set it back afterwards.

## 5. MQTT and Prometheus from the service (3.6, 3.8, 3.10)

Skip what you don't run.

- [ ] Settings → Integrations → MQTT with your broker, **Home Assistant discovery** on. In Home Assistant: a device for this computer and one per UPS, with values that change when you pull the plug. The UPS's **Energy** sensor can be added to the Energy dashboard.
- [ ] Prometheus on: `http://localhost:9199/metrics` in a browser here shows `network_ups_tools_…` and `winnutng_…` lines; `http://localhost:9199/status.json` shows the same JSON as `--status --json` (3.10).
- [ ] With **Let other computers read them** on and the port allowed in Windows Firewall, your Prometheus scrapes it; a nut_exporter Grafana dashboard shows the UPS.
- [ ] Restart the computer: both come back by themselves before anyone logs on (the broker shows the computer *online*).

## 6. Starting again when the power returns (3.9) — cuts power for real

**Everything on that UPS loses power** a couple of minutes after this computer shuts down, even if mains is back. Do this only when that's fine, and save your work first. It can't be tried in test mode: test mode only logs *would ask … to turn its output off*.

- [ ] In the BIOS or UEFI: *Restore on AC power loss* (or similar) set to **Power On**.
- [ ] On the NUT server, the UPS's user in `upsd.users` has `instcmds = shutdown.return` and `actions = SET`.
- [ ] Settings → UPSes → **Start this computer again when the power returns**, delay 2 minutes. Settings → Shutdown: Test mode **off**, a short limit (for example 1 minute on battery), action **Shut down**.
- [ ] Pull the plug and leave it out. The computer shuts down; Event Log (afterwards) has **1016**, *UPS asked to restart this computer*.
- [ ] Plug it back in after the computer is off. The UPS turns its output off once the delay is over, then on again, and the computer starts by itself.
- [ ] Note what the UPS did if any of that differs, and whether the computer's own NUT primary (if there is one) did something too.
- [ ] Turn Test mode back on.

## 7. Scheduled restart (3.7) — restarts for real

- [ ] Settings → Shutdown → **Add schedule**: **Restart**, today, 5 minutes from now, countdown 1 minute. Test mode **off**.
- [ ] The countdown window appears; let it run out. The computer restarts, and Windows records it as planned (Event Viewer → System, event 1074).
- [ ] After the restart, the same schedule doesn't run again within those minutes (`schedules.json` stops it).
- [ ] Remove the schedule and turn Test mode back on.

## 8. Sleep and hibernate (3.0, 3.7) — needs another computer

This desktop supports no sleep state (`powercfg /a`), so this needs a laptop or another PC with WinNUT-ng installed.

- [ ] `powercfg /a` on it, and note which states it has (S3, or *Standby (S0 Low Power Idle)* for Modern Standby, and Hibernate).
- [ ] Settings → UPSes → this computer's UPS → its own action **Sleep**. Test mode off. Pull the plug: it sleeps; plug back in, wake it: WinNUT-ng reconnects and the history shows the gap.
- [ ] The same with **Hibernate** (3.7's action per UPS).
- [ ] With two UPSes in **only when no UPS can carry this computer**: pull one UPS's plug, nothing happens; pull both, it sleeps.
- [ ] A wake while nobody is at it: a Task Scheduler task a few minutes ahead with **Wake the computer to run this task**, then pull the plug so it sleeps during a countdown, and leave it. When the task wakes it on battery, the countdown goes on for at least 30 more seconds, and then it sleeps or shuts down again.

## 9. SSH command (3.10) — needs a NAS or Linux machine with SSH

Try a harmless command first: **Test** runs the command for real, also in test mode.

- [ ] On the server: a user for WinNUT-ng with a key. On Windows: `ssh-keygen -t ed25519 -f winnut_key` (no passphrase, or one you enter in Settings), then add `winnut_key.pub` to the user's `~/.ssh/authorized_keys` on the server.
- [ ] Settings → Actions → Add → **SSH command**: host, user, **Load key file…** (`winnut_key`, not the `.pub`).
- [ ] **Check host key**, then compare with the server's own: on the server, `ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub`. The SHA256 part must be the same. **Trust this key**.
- [ ] Command `echo {ups} {event} > /tmp/winnut-test.txt`, **Test**: Activity says it ran; the file on the server has the UPS name and *Test*.
- [ ] Optional, a changed key: on a test server you can reinstall, regenerate its host key (`sudo ssh-keygen -A` after removing the old keys) and **Test** again. The action is refused and Activity names both keys; **Check host key** shows the new one to trust.
- [ ] The real command: allow it without a password on the server (`sudo visudo -f /etc/sudoers.d/winnut`, with `winnut ALL=(root) NOPASSWD: /usr/sbin/poweroff`), then **Start from → Linux or NAS** (or Synology). Don't press Test unless the NAS may power off now.
- [ ] With Test mode off and a real countdown (as in part 3), the NAS shuts down when the countdown starts, and its output appears in Activity and the log. Turn it back on afterwards.
- [ ] A password instead of a key, if your server allows passwords: remove the key, enter the password, **Test** with the harmless command.

## 10. Hyper-V guests (3.10) — needs Hyper-V and the service

On a computer with Hyper-V and the WinNUT-ng service. Use a guest you don't mind stopping.

- [ ] Settings → Shutdown → **Hyper-V virtual machines**: on, **Save their state**, **Only these guests** = your test guest's name as Hyper-V Manager shows it.
- [ ] In test mode, run an outage to the end of the countdown (as in part 3): the service's log says which guest it would save, and the guest keeps running.
- [ ] Test mode off: at the end of the countdown the guest is **Saved** in Hyper-V Manager before Windows shuts down, and the log says so. After the restart, start the guest; it resumes.
- [ ] **Shut them down** instead: the guest shuts down cleanly (with integration services), within the time limit.
- [ ] A guest that takes longer than the time limit (set it to 30 s): the log names it as still running, and the shutdown goes on.

## 11. Webhook presets (3.10)

For each service you use: **Start from**, fill in the parts in angle brackets, **Test**.

- [ ] **Telegram:** a bot from @BotFather (its token) and your chat id; the test message arrives.
- [ ] **Pushover:** your app token and user key; the message arrives. Then put **Shutdown countdown started** on the action and run part 3's outage: that message comes as high priority (`{priority}` = 1), while **Power failure** comes as normal.
- [ ] **Microsoft Teams:** a channel's **Workflows → Post to a channel when a webhook request is received**, its URL; the card appears in the channel with the UPS and event.

## 12. Deployment (3.3) — needs a spare computer or VM

- [ ] On the computer you've set up: Settings → **Export settings…**, with the secrets kept and a passphrase.
- [ ] On the spare one, from an elevated prompt, with the MSI:
  ```powershell
  msiexec /i WinNUT-ng-3.10.0-rc.1-x64.msi /qn SERVICE=1 SETTINGSFILE="C:\path\settings.winnut-ng.json" SETTINGSPASSPHRASE="your passphrase"
  ```
  The service starts with your UPSes and limits, before anyone opens WinNUT-ng.
- [ ] Or after installing: `WinNUT-ng.exe --import "settings.winnut-ng.json" --machine --passphrase-file pass.txt` from an elevated prompt; exit code 0, and the service restarts with the settings.
- [ ] A wrong passphrase gives exit code 2 and changes nothing.

## Afterwards

- [ ] Put back anything you changed for the tests: Test mode, limits, schedules, the restart option, the update hour.
- [ ] Note each part as passed, failed (with the log excerpt) or skipped, and which UPS model and NUT version you used.
