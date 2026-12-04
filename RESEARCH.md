# WinNUT-ng research

The plan built on this research is in [PLAN.md](PLAN.md), and the release-by-release version is in [ROADMAP.md](ROADMAP.md).

This file collects the raw findings behind those two files: upstream issues, pull requests and discussions, other Windows NUT clients, NUT protocol behaviour, server quirks, distribution, and translations. Nothing here is new research; it is gathered from the research done on 2026-12-01/02.

**Conventions**
- Issue and PR numbers like #46 are in [nutdotnet/WinNUT-Client](https://github.com/nutdotnet/WinNUT-Client) unless stated otherwise. "Disc." means a discussion there. `gawindx#N` is in [gawindx/WinNUT-Client](https://github.com/gawindx/WinNUT-Client), and `nut#N` is in [networkupstools/nut](https://github.com/networkupstools/nut).
- The **Release** column says which WinNUT-ng release a finding feeds into:

| Tag | Meaning |
|---|---|
| a1 | 3.0.0-alpha.1, already in the first release |
| a2 | 3.0.0-alpha.2, released |
| a3 | 3.0.0-alpha.3, released |
| a4 | 3.0.0-alpha.4, released |
| b1 | 3.0.0-beta.1, Windows service mode, planned |
| b2 | 3.0.0-beta.2, event actions and outage history, planned |
| 3.0 | 3.0.0, per-UPS power policy, planned |
| Later | the "Later" list in ROADMAP.md |
| Dist | distribution and reach |
| No | not planned |
| — | context only, or not clear |

## Contents

1. [How the research was done](#how-the-research-was-done)
2. [Upstream WinNUT-Client](#upstream-winnut-client)
3. [Coco.Nut and the NUT.Net library](#coconut-and-the-nutnet-library)
4. [Other Windows NUT clients](#other-windows-nut-clients)
5. [Official NUT for Windows](#official-nut-for-windows)
6. [NUT protocol and upsmon behaviour](#nut-protocol-and-upsmon-behaviour)
7. [Server, NAS and device quirks](#server-nas-and-device-quirks)
8. [Windows integration findings](#windows-integration-findings)
9. [Distribution: WinGet, code signing, install guides](#distribution-winget-code-signing-install-guides)
10. [Languages and translation](#languages-and-translation)
11. [Problems found in WinNUT-ng's own code](#problems-found-in-winnut-ngs-own-code)
12. [Not found or uncertain](#not-found-or-uncertain)

## How the research was done

| Strand | Method | Scope |
|---|---|---|
| Upstream issues | `gh` CLI, every thread read or skimmed | All 126 issues (#1–#246) |
| Upstream PRs, discussions, releases | `gh` CLI and GraphQL, 2026-12-01 | 69 PRs, 51 discussions, 27 releases, the wiki, the nutdotnet org |
| #40, Coco.Nut, NUT.Net | `gh`, plus shallow clones of `SebastianOehm/Coco.Nut@preMain` and `nutdotnet/nutdotnet` (not built or run) | Side-by-side with `WinNutNg.Nut` |
| Other Windows clients | Web search, web fetch, GitHub API (stars and dates as of 2026-12-02) | GitHub, NUT site and wiki, Netgate, Unraid and Synoforum forums |
| Languages | `gh`, web fetch, a scan of about 2,000 issue and comment texts in both upstream repos | Upstream, forks, Coco.Nut, NAS vendors, Steam survey |

- Nothing was posted on GitHub or anywhere else.
- Reddit could not be reached; the search tool blocks reddit.com.
- Every problem under [Problems found in WinNUT-ng's own code](#problems-found-in-winnut-ngs-own-code) was then confirmed by reading our code.

## Upstream WinNUT-Client

### State and activity

| Fact | Value |
|---|---|
| Language and framework | VB.NET WinForms on .NET Framework 4.8 (PR #53), built in VS2022 |
| License | GPL-3.0 |
| Stars, forks | 460 stars, 41 forks (2026-12-01) |
| Default branch | `dev-2.3`. Last code commit 2025-12-27; none in 2026. `main` last touched 2023-11-15. |
| Last push | 2026-04-25 |
| Maintainer activity | Still answers discussions, most recently 2026-12-01 (disc. #234) |
| Maintainers | Effectively one: gbakeman, 380 commits. The original author, gawindx, has 157 commits and is inactive. Others are drive-by translation or fix PRs. |
| Issues | 126 total: 44 open, 82 closed. (The client survey counted 46 open; the full issue read counted 44.) |
| Internal or developer-only issues | #15, 29, 40, 42, 58, 81, 85, 89, 91, 93, 97, 102, 109, 115, 132, 133, 173, 174, 177, 218, 225, 226 |
| Build numbers | Days since 2000-01-01 (wiki "Development" page) |

**Wiki** (4 pages)
- Home.
- Development: VB.NET on .NET Framework 4.8 in VS2022. Goals: MVC, separate worker and GUI threads, data binding.
- NUT-Protocol: error codes, created 2025-11-29.
- Translations: uses the Multilingual App Toolkit, which Microsoft has deprecated (#226).

**nutdotnet organisation repos**

| Repo | What it is | Last push |
|---|---|---|
| WinNUT-Client | The VB.NET WinForms app (GPL-3) | 2026-04-25 |
| AGauge | MIT fork of a C# gauge control, on NuGet as AGauge.Classic | 2024-07 |
| nutdotnet.github.io | The org website | 2024-04 |
| Coco.Nut | The announced successor: a README and issue templates only, 50 stars | 2022-08-07 |
| nutdotnet | NUT.Net, a C# library on .NET Standard 2.0 (NuGet `NUTDotNetClient` 0.2.0) | 2022-02 |

**gawindx/WinNUT-Client**, the line before nutdotnet took over, ended at v2.0.7722.30975 (2021-02). It has 489 stars and was archived in February 2025 ([NUT projects page](https://networkupstools.org/projects.html)). Most install guides still point to it.

### Direction and maintainer statements

| Where | When | What gbakeman said |
|---|---|---|
| #15 | 2022 | "I don't think it makes sense to try and port to .NET 5 or later." The app stays on .NET Framework 4.8. |
| #24 | 2022-09-01 | WinNUT "is showing its age and may be in need of a redesign"; planning moved to the Coco.Nut discussions. |
| #32 | 2022-10-20 | Only fixing bugs and translations. Coco.Nut is meant to be "a modern version of WinNUT with up-to-date UI and .Net frameworks". Also: "I'd love to have someone contributing code". |
| [#40](https://github.com/nutdotnet/WinNUT-Client/issues/40) | 2022-10-21 | Coco.Nut, in C# on "most likely MAUI", would replace WinNUT entirely, built on the nutdotnet library (then at "Minimum Viable Product"). WinNUT gets a stable 2.2 and maybe a final 2.3, then goes legacy. Pinned and closed 33 seconds after posting. |
| #55 | 2022-11-14 | "I'll look into the service mode and see what can be done." |
| #90 | 2023-06-06 | Multi-UPS monitoring will likely come in a next iteration (Coco.Nut). Interested in redundant-PSU and server use. |
| Disc. #127 (v2.2.8719 notes) | 2023-11 | Will keep releasing WinNUT "before I officially consider the project complete and deprecated", and plans to "integrate the NUT.Net library". |
| Coco.Nut disc. #9 | 2023 | Would try "integrating the NUT.Net client library into WinNUT" first. |
| Disc. #161 | 2024-06-24 | Service mode is "definitely a desired feature but not something that will be ready any time soon". |
| Disc. #185 | — | "a second brain and pair of eyes is always appreciated". |
| Disc. #207 | 2025-02-08 | "WinNUT has become more of a platform for me to test future designs and technology." |
| Disc. #210 | 2025-05 | "still a lot of structural work I need to do in WinNUT". |
| Disc. #213 | 2025-06-22 | "swamped with other things". |
| #40 | 2025-08-27 | Answering "Status?": "Still alive and being worked on!" |
| #85 | 2026-04-24 | "Decided on ClickOnce for now". |
| Disc. #240 | 2026-07 | "I'd like some kind of generalized events system." Agreed to add an on-battery timer. WinNUT has no fail-safe for a lost server. |

- The 2.3.9437 release notes say the delays took "much more time… than I had expected".
- The README says "The time has come to retire this iteration of WinNUT".
- Nobody upstream has commented on an outside rewrite.

### Releases

| Line | Releases | Notes |
|---|---|---|
| gawindx | up to v2.0.7722.30975 | Still what WinGet and old guides deliver |
| 2.2 | Pre-releases v2.2.8253 (2022-08-06) to v2.2.8693; **v2.2.8719 (2023-11-15)** | v2.2.8719 is still the only "Latest" stable release |
| 2.3 | Pre-releases only, v2.3.8754 (2023-12) to **v2.3.9492 (2025-12-27)** | v2.3.8800: new settings system. v2.3.8824: unavailable variables reported as out-of-range values instead of nominal ones. v2.3.8970: AGauge split out, protocol 1.3. v2.3.8988: Octokit updater. |
| v2.3.9437 | 2025-11-02 | ClickOnce build workflow, toast fix, fr/de translations, #217 runtime fix, #215 variable fallbacks |
| v2.3.9452 | 2025-11-17 | Socket and race rework (#227) |
| v2.3.9492 | 2025-12-27 | 5 s timeout and UI-freeze fix (#230), variable list copy/save (#229), credential validation (#231) |

Planned in #97: semver from 2.4, dual ClickOnce and MSI releases, and the MSI dropped in 2.5.

### Issues by theme

N=X is the number of comments.

| Theme | Issues | Demand | Problem or request | Release |
|---|---|---|---|---|
| No reconnect after sleep, resume or network loss | #4, #27, #63, #66, #104, #145, #162, #233 | **Largest cluster, about 120 comments** (#162 N=41, #104 N=24, #27 N=22). #233 still open. | Stuck on "Try reconnect 1/30". Network not up yet at boot or resume. A reconnect "succeeds" but polling never resumes. Notifications out of order on resume. | a1, a3 |
| Never give up reconnecting, quietly | #65 (N=18), #124 | High | NAS off overnight, or upsd stopped an hour for backups. Unlimited retries, one "lost" and one "restored" toast. | a1 |
| Dead link not detected, UI hangs | #223 (N=23), #237, #182 (N=30) | High | UI froze for the socket timeout after a cable pull. Exit hung. A failed re-LOGIN skipped the "Connected" handlers. | a1 |
| Shutdown fires wrongly or not at all | #2, #27, #55, #70, #157, #159, #195 (N=9) | High; the core function | Hibernate hung. Sleep never fired. A stale FSD flag shut down on mains. Unavailable runtime (-1) shut down at once with the limit at 0. | a3 |
| Unavailable variables shown as fake or clamped values | #116, #136 (N=20), #197, #74, #126, #184, #202, #203, #122, #192, #117 | High | 2.x showed fallbacks (12 V, 220 V, 20 %). Later versions showed -1 clamped to the gauge minimum. Users want "N/A" or a hidden gauge. | a3 |
| Wattage and load wrong | #41 (N=21), #120, #150, #122, #69 | High | Use `ups.realpower` / `output.realpower` directly, no hard-coded power factor, a manual nominal-watts override. | a1 (estimate chain), 3.0 (override) |
| Gauge ranges and calibration | #18, #24, #170, #197 | Medium | Detect ranges from nominal values. Out-of-range values showed garbage. | a1 |
| Wrong UPS name or discovery | #14, #73 (N=22), #194, #239 (N=21) | High | Synology needs `ups`, Asustor `asustor`, UniFi the device ID. Cryptic errors. | a1, a3 |
| ACCESS-DENIED, Synology allow list, LOGIN | #79, #80, #82, #83, #94, #99, #96, #106, #68 | High, about 50 comments | Crash on ACCESS-DENIED at LOGOUT. LOGIN should be optional. A "whitelist this PC in DSM" hint. | a1, a3 |
| Locale and number-format crashes | #3, #5, #35, #45, #78, #123, #128, #129, #211 | High, about 60 comments | German tooltip over 64 characters. yyyy-MM-dd short date crashed. FormatException and OverflowException parsing numbers. | a1 |
| Settings persistence, migration, export | #1 (N=18), #100, #135, #121, #224 (N=16), #9, #242 | Medium | WMI-based crypto failed. Settings lost on upgrade. A copied config crashed on DPAPI decrypt. Export/import. Connection changes needed a restart. | a1, a3, 3.0 |
| Log location and behaviour | #43, #61, #75, #110, #142, #191 | Low to medium | Logs written to C:\ or the app folder. Controls wrongly disabled. Log stopped about 2:35 am each day. | a1 |
| Tray, exit, start with Windows | #105, #67, #103, #243 | Medium | Couldn't exit with close-to-tray on. Run key kept a stale path. Charge and alarm state in the tray icon. | a1, a3 |
| Notifications | #44, #145, #182, #232, #233 | Medium | Toasts missing, misordered or spammy. Windows lists the app several times. | a1 |
| Installer, upgrade, signing, updates | #26, #47, #60, #167, #84 (N=10), #175 | Medium | MSI upgrades broken by file versioning. SmartScreen warnings. No periodic update check. | a1, a2, No (signing) |
| Translations | #31, #32, #118, #246, #58, #226 | Medium | Untranslated strings, translator context, language choice, an Arabic offer. | See [Languages](#languages-and-translation) |
| Windows service | #46 (also cited in #55, #63, #243) | **High, oldest open feature request** | Monitoring and shutdown with nobody logged in. | b1 |
| Custom actions and scripts | #92, #68 | High: "a frequent user request" | Run a batch file or SSH command on OB/LB, notify, then delay. | b2 |
| Several UPSes | #90, #24 | Medium | Redundant PSUs: shut down only if *both* are low. | a1 (OR), 3.0 (AND) |
| Countdown cancel, primary's time left | #244 | New | Cancel button; tray tooltip "PC: 2:10, NAS: 3:40". | a3 (Cancel) |
| Outage history | #245 | New | Start, duration, lowest charge and runtime, shutdown yes/no, CSV. | b2 |
| Hypervisor awareness | #76 | Low | Switch NUT server by the VM's host. Reporter agreed it is out of scope. | No |
| Modern UI | #77 | Low | Nicer gauges. | a1 |

### Feature requests in detail

What each request asks for, in the reporter's terms.

| # | Title | Opened | State | Asks for | Release |
|---|---|---|---|---|---|
| [#46](https://github.com/nutdotnet/WinNUT-Client/issues/46) | WinNUT as a Windows Service | 2022-10 | Open | Monitoring and shutdown without a logged-in user. NSSM worked only when run as the user whose settings existed (settings lived in HKCU). Users stayed on WinNUT 2.0.0.4a because it "can run as a service" (#55). [hartez/WinNUT-Service](https://github.com/hartez/WinNUT-Service) was suggested as a starting point. | b1 |
| [#92](https://github.com/nutdotnet/WinNUT-Client/issues/92) | Custom actions and events system | 2023-06 | Open | On events (state changes such as on battery or on line), run actions: notify, wait, power down, run a script. Could replace the hard-coded notification, shutdown and update-check systems. Links #144 ("stop action after waiting on battery power for x amount of time") and disc. #158. One user wants to SSH-shut down a UniFi NVR before the PC. | b2 |
| [#68](https://github.com/nutdotnet/WinNUT-Client/issues/68) | Unable to establish connection (pfSense plugin NUT) | 2022-12 | Closed | Includes "How do I now run a Windows batch file when an event occurs?" | b2 |
| [#90](https://github.com/nutdotnet/WinNUT-Client/issues/90) | Monitor more than one UPS | 2023-06 | Closed | Servers with redundant PSUs on redundant UPSes: monitor two or more UPSes, "only shutdown if both are at a specific battery level". | 3.0 |
| [#69](https://github.com/nutdotnet/WinNUT-Client/issues/69) | Ability to overwrite UPS value | 2022-12 | Open | Tell WinNUT the UPS outputs e.g. 1400 W so it can compute watts from load %. Maintainer: "turning out to be a popular issue". | 3.0 |
| [#120](https://github.com/nutdotnet/WinNUT-Client/issues/120) | UPS load wattage calibrate | 2023-11 | Closed | `ups.realpower.nominal` reported 516 W on a ~1320 W CPS OR2200PFCRT2U. | 3.0 |
| [#136](https://github.com/nutdotnet/WinNUT-Client/issues/136) | Gauges clamping to minimum when variable is unavailable | 2024-02 | Open | Eaton 9E 2000i without `battery.voltage` showed 6 V. Battery voltage limits for UPSes that report none. | a3 (display), 3.0 (limits) |
| [#121](https://github.com/nutdotnet/WinNUT-Client/issues/121) | Export settings for transfer/backup | 2023-11 | Open | WinNUT 1.x used one ini file for many PCs; wants a quick export and import. | 3.0 |
| [#224](https://github.com/nutdotnet/WinNUT-Client/issues/224) | Crash decrypting strings encrypted in different environment | 2025-11 | Open | 2.3.9437 on Server 2025 crashed on first run. Fix: catch `CryptographicException`, clear the credential, tell the user. | 3.0 |
| [#243](https://github.com/nutdotnet/WinNUT-Client/issues/243) | Tray icon showing battery level and alarm state | 2026-11 | Open | Battery level in the icon, coloured green/amber/red; a distinct alarm icon on battery, low battery or connection lost, with the reason in the tooltip; closing never stops monitoring; exit only from the tray. Calls #46 the fuller fix. | a1 |
| [#244](https://github.com/nutdotnet/WinNUT-Client/issues/244) | Cancel button for the shutdown countdown, and time left for the NUT primary | 2026-11 | Open | A Cancel button; automatic cancel on mains return; a tray tooltip such as "PC: 2:10, NAS: 3:40, battery 82%". Use case: the NAS is the primary and shuts down after 5 min; the PC must go first. | a3 (Cancel); NAS time not planned |
| [#245](https://github.com/nutdotnet/WinNUT-Client/issues/245) | Outage history log | 2026-11 | Open | Start and end, duration, lowest charge and runtime, whether a shutdown happened; viewable and exportable as CSV. To see how often power fails, plan capacity, notice battery ageing. | b2 |
| [#246](https://github.com/nutdotnet/WinNUT-Client/issues/246) | Offer: Arabic translation | 2026-11-24 | Open | A volunteer offers Arabic and asks whether right-to-left is wanted. | See [Languages](#languages-and-translation) |
| [#65](https://github.com/nutdotnet/WinNUT-Client/issues/65) | Smarter/Quieter/Indefinite Reconnection | 2022-11 | Closed | Reconnect forever, quietly; ideally check the adapter and route first. | a1 |
| [#24](https://github.com/nutdotnet/WinNUT-Client/issues/24) | Autodetect value ranges and gauge settings | 2022-09 | Open | Gauges assumed 220 V on a 120 V grid; also wants to pick which UPS to view. | a1 |
| [#118](https://github.com/nutdotnet/WinNUT-Client/issues/118) | Allow overriding the current locale | 2023-11 | Open | A language picker; keep logs in English. Based on gawindx#175. | a1 |
| [#96](https://github.com/nutdotnet/WinNUT-Client/issues/96) | Better handling of ACCESS-DENIED (Synology DSM) | 2023-08 | Open | DSM's modified upsd has a client allow list; detect it and prompt the user. | a3 |
| [#194](https://github.com/nutdotnet/WinNUT-Client/issues/194) | Better handle of invalid UPS name | 2024-11 | Open | Show an error for a bad name; offer a list from `LIST UPS`; some servers don't support `LIST UPS`. | a1, a3 |
| [#106](https://github.com/nutdotnet/WinNUT-Client/issues/106) | Better communication around `LOGIN` | 2023-10 | Open | Per the [protocol manual](https://networkupstools.org/docs/developer-guide.chunked/ar01s09.html#_login), LOGIN is only needed to coordinate shutdown; send it only when the user asks. | a1 |
| [#84](https://github.com/nutdotnet/WinNUT-Client/issues/84) | EV Certificate signing | 2023-03 | Open | Sign to avoid Defender warnings. An open-source developer offered to sign general releases with his own certificate, which needs manual signing. | No |
| [#91](https://github.com/nutdotnet/WinNUT-Client/issues/91) | Improve project visibility | 2023-06 | Open | People keep finding the old gawindx repo first. | Dist |
| [#175](https://github.com/nutdotnet/WinNUT-Client/issues/175) | Check for updates on a timer | 2024-08 | Open | Only checked at start-up. | — |
| [#232](https://github.com/nutdotnet/WinNUT-Client/issues/232) | Appears multiple times in notification settings | 2025-12 | Open | One entry expected, even with several builds installed. | a1 |
| [#67](https://github.com/nutdotnet/WinNUT-Client/issues/67) | Portable version uses wrong path for "Start with Windows" | 2022-12 | Closed | The Run key pointed to the Program Files copy, not the portable one. | a3 |
| [#195](https://github.com/nutdotnet/WinNUT-Client/issues/195) | Shuts down immediately when runtime is "Unavailable", even with the trigger at 0 | 2024-11 | Closed | 0 should disable a check; also an AND/OR choice between charge and runtime limits. Fixed upstream by PR #217. | a3 |
| [#242](https://github.com/nutdotnet/WinNUT-Client/issues/242) | New connection settings not applied until restart | 2026-11 | Open | Same as #9 (2022). | a1 |

### Pull requests

69 PRs; only 2 open. #6, #12, #22 and #199 were closed unmerged, all replaced by later PRs. No feature PR was abandoned.

| PR | What it did | Release |
|---|---|---|
| #7 | Hibernate/suspend on Win10; shutdown timer cleared after resume | a1 |
| #11, #20, #64 | Connection-loss handling, stuck UI, a `streamInUse` latch left locked | a1 |
| #25 | Retries `DATA-STALE` 3 times, then uses a fallback and raises an event | a3 |
| #33, #36 | Re-enabled the runtime calculation and the stop-action system | a1 |
| #37 | Validates the poll interval (0 used to crash). Disc. #213 still saw a default of 0 that never connected. | a1 |
| #49 | Replaced a WMI-derived crypto key with DPAPI | a1 |
| #57 | Respects "Follow FSD" | a1, a3 |
| #71 | `UPS_States` enum values weren't powers of 2, so FSD transitions were never detected. Keep flags bitwise and test it. | a1 |
| #86, #88 | Synology: LOGIN succeeds, then LOGOUT returns ACCESS-DENIED. Hardened login. | a1 |
| #112, #151 | Load and watts: `ups.realpower`, nominal × 0.8 PF, output V×I for Huawei | a1 |
| #114, #140 | Settings moved from HKCU registry to .NET `user.config` (`SerializedProtectedString`/DPAPI), with a migration wizard | a1 (2.3+), a3 (registry) |
| #125 | FormatException from parsing invariant numbers in the user's locale | a1 |
| #131 | Unavailable variables show −1 instead of a plausible fake value. Clamping stays open as #136. | a3 |
| #137, #152 | `ALARM` status flag; zh-CN translation | a1 |
| #160 | Ukrainian translation | a1 |
| #163 | Resume from sleep, protocol 1.3, corrected LOGIN syntax, LOGIN non-fatal | a1 |
| #171 | Reconnect indefinitely with fewer notifications | a1 |
| #176 | Update check via Octokit | a1 |
| #180 | ClickOnce build workflow | — (we ship MSI and portable) |
| #183 | "Connected" toast and logged-in state | a1 |
| #215 | Tries variable names in order (`ups.mfr` → `device.mfr`) | a1 |
| #217 | Fixes #195: shutdown fired at once when `battery.runtime` was unavailable | a3 |
| #227, #230 | 5 s socket timeout and a race fix (#223). Upstream stays synchronous with the UI. | a1 |
| #229 | Variable list copy and save to file | a1 |
| #231 | Checks that stored credentials decrypt; logs a warning if not | 3.0 |
| #8, #23, #30, #119, #160, #196, #200 | Translations (de, zh-TW, uk, fr) | — |
| **#241** (open, 2026-07-21) | Editable power factor (default 0.95) and nominal VA for watts. Maintainer: a "requested feature by our users". | 3.0 |
| #205 (open) | CI workaround | — |

**Work that never landed** (no PR was ever opened)
- Service mode: #46, still open. Users rely on NSSM or AlwaysUp (disc. #161).
- Events and scripting: #92, still open (disc. #158, #236, #240).
- Prefs GUI rewrite: #102.
- Full ClickOnce migration: #97.
- Branch `109-list_var_gui-upgrade`: a UPS-variable class, stalled since 2023-10-15.
- NUT.Net integration (#132), never done.
- The Coco.Nut UI rewrite, never started.

### Discussions

51 discussions.

| Disc. | Topic | Findings | Release |
|---|---|---|---|
| #146 | Shut down on ONLINE → ONBATT | Wants a shutdown option on the state change plus a delay. The maintainer suggested existing settings. | a3 |
| #158 | Timed shutdown, auto restore connection | Shut the PC down after a set time on battery, so it goes before the NAS stops serving NUT. Workaround from the maintainer: battery limit 100 % plus "Delay to Shutdown". He confirmed shutdown conditions are evaluated only once the UPS is on battery. The user found WinNUT through old Google results and posted on the [Synology forum](https://community.synology.com/enu/forum/1/post/188123). | a3 |
| #161 | Running as a service | WinNUT keeps monitoring while locked, but not when no user is signed in. `sc.exe create` failed, Task Scheduler failed, AlwaysUp worked, and NSSM "worked perfectly" running as the user. Goal: shut down a Hyper-V Windows server. | b1 |
| #186 | WinNUT and NUT server for Windows | WinNUT 2.2 against [NUT-Installer-2.6.5-6.msi](https://www.networkupstools.org/package/windows/NUT-Installer-2.6.5-6.msi) got `ERR INVALID-ARGUMENT` on LOGIN. Pre-release 2.3.8988 worked. | a1 |
| #206 | Won't run after a Windows 11 update | After KB5050009 (2025-01) the window drew nothing. Settings live at `%LOCALAPPDATA%\NUTDotNet\WinNUT-Client.exe_Url_*\<version>\user.config`; logs at `%LOCALAPPDATA%\NUTDotNet\WinNUT Client\<version>\`. Reinstalling showed a Defender "unrecognised app" warning; the maintainer hoped to start signing "with... something". | a1, a3 |
| #207 | Multiple UPS access | A user with three UPSes. | a1 |
| #209 | Server 2019 and .NET 4.8 | .NET 4.8 does install on Server 2019 after all. | — |
| #210 | Dark theme | WinNUT only switches icon sets with the Windows theme. | a1 |
| #213 | New user initial experience | CyberPower CP1500PFCLCDa on an Asustor NAS. Default poll interval 0 never connected and gave no error. Gauges defaulted to European voltages and frequency. WinGet installed 2.0.7722.30975. Variable properties couldn't be selected for copying. | a1, Dist |
| #222 | NUT server for Synology in a container | The DS923+ NUT server is "12 years old" and Synology won't update it. The maintainer pointed to [instantlinux/nut-upsd](https://hub.docker.com/r/instantlinux/nut-upsd/) and a [Netgate thread](https://forum.netgate.com/topic/198996/docker-container-for-nut-server). | — |
| #236 | Custom script instead of shutting down | Wants actions before shutdown, then shut down when ready. Maintainer (2026-04-13): no scripting system yet; follow #92. | b2 |
| #240 | Call for documentation | How shutdown options, delays and FSD work. The user proposed a third trigger, time on battery, and a "lost connection" countdown. Maintainer: no fail-safe exists; pointed to the [upsmon.conf docs](https://networkupstools.org/docs/man/upsmon.conf.html). Another user found WinNUT locks up when the NUT server is offline. | a3 |
| #143, #179, #206 | Defender false positives and unsigned binaries | | No |
| #144, #222 | Synology and old-NUT quirks | | a3 |
| #139, #155, #156, #188, #189, #208, #213, #247 | Wrong gauge readings, calibration, missing variables | | a1, a3 |

## Coco.Nut and the NUT.Net library

### Issue #40 and nutdotnet/Coco.Nut

- [#40](https://github.com/nutdotnet/WinNUT-Client/issues/40), "Legacy and Future of WinNUT", is an announcement, not a decision thread (see the maintainer table above).
- Anutrix asked "Status?" on 2025-08-26; gbakeman replied on 2025-08-27.
- SebastianOehm posted his `preMain` proof of concept in #40 on 2026-10-09, and in Coco.Nut #1 on 2026-09-26. gbakeman has not replied in either thread.
- [nutdotnet/Coco.Nut](https://github.com/nutdotnet/Coco.Nut): GPL-3.0, 50 stars, 2 commits from 2022-08-07 and a 2-line README.
  - Issue #1, "Core Plan" (2022): MAUI, data history, several servers and UPSes, an actions system. Users added: a Windows "virtual battery" (Win32_Battery), running as a service, macOS, external scripts.
  - Issue #8, "Is this project dead?", was turned into a discussion and locked on 2023-10-23.
- **What it means:** no active official successor exists, so WinNUT-ng duplicates no live upstream work. Three C# efforts overlap: WinNUT-ng, Sebastian's fork and the dormant NUT.Net.

### nutdotnet/nutdotnet (NUT.Net)

- NuGet `NUTDotNetClient` 0.2.0-alpha, about 48.9k downloads, netstandard2.0. Depends on `NUTDotNetShared` (>= 0.2.0-alpha). Last updated 2021-09-18 on NuGet; repo last pushed 2022-02-09.
- Synchronous: `NUTClient.Connect()`, and `SendQuery` built on `StreamReader.ReadLine`.
- Covers the full protocol surface, including LIST ENUM, LIST RANGE and GET TYPE.
- Open issues: STARTTLS (#15), connection monitoring (#24), async and events (#27).
- Sebastian's PLAN.md rejects it as "last updated 2022, MVP state".
- Used by hartez/WinNUT-Service.
- Not a client library, but also on NuGet: `Ipercube.NUT.Ups.Query` 1.0.1, which bundles `upsc.exe` and its native libraries.

### SebastianOehm/Coco.Nut, `preMain` branch

[Repo](https://github.com/SebastianOehm/Coco.Nut/tree/preMain)

| Aspect | Finding |
|---|---|
| History | Fork created 2026-09-26. 85 commits ahead of `main`, 0 behind. Last push 2026-10-22. Release `v0.3.2-pre.48`, about 10 pre-releases since `v0.1.0-pre.11`. PR #6 calls it "a proof of concept for a possible future successor". |
| Authorship | README "Use of AI": most code written by Claude Code agents; commits authored by "Claude". |
| Stack | C#, `net10.0`, Avalonia 11.3, CommunityToolkit.Mvvm, SQLite, Velopack. Builds for Windows, Linux and macOS. |
| License | GPL-3.0-or-later, compatible with ours both ways |
| Packaging | NUT client lives in `src/CocoNut.Core/Nut/`, with Microsoft.Data.Sqlite and ProtectedData in the same assembly. Nothing on NuGet. |
| API | Async with `CancellationToken`, behind `INutClient`: `ConnectAsync`, `DisconnectAsync` (sends LOGOUT), `ConnectionLost` event, VER, NETVER, USERNAME/PASSWORD, LOGIN, GET VAR, GET DESC, LIST VAR/UPS/CMD. |
| Not supported | SET VAR, INSTCMD, STARTTLS, LIST RW/ENUM/RANGE/CLIENT, GET CMDDESC/UPSDESC/NUMLOGINS/TYPE. Deferred to "later". |
| Transport | Requests serialised with `SemaphoreSlim`. One timeout, 5 s by default, covers the lock wait and the request. A `LineReader` caps lines at 64 KiB. `ConnectionLost` raised after the lock is released. |
| Errors | `ERR` replies become `NutException` and the connection stays usable. Transport failures are `IOException`; `NutTimeoutException` derives from it. Unknown codes and malformed replies both map to `Unrecognized`. Unrecognised list lines throw. |
| Monitor | `PeriodicTimer` and `TimeProvider`. Reconnect backoff 5 s doubling to 30 s. Detects a suspend/resume clock gap and forces a reconnect. Retries DATA-STALE up to 3 times. Isolates exceptions per event subscriber. A new client per attempt via `Func<INutClient>`. |
| Tests | 740 `[Fact]`/`[Theory]`, 46 for the NUT client, against a fake server and fake client. CI on Windows, Ubuntu and macOS. |
| App features | SQLite history with charts, a rule engine with webhooks and commands, WinNUT 2.x import, 7 languages. One UPS only. |

### Side by side: the NUT client layer

| | WinNutNg.Nut | Coco.Nut preMain |
|---|---|---|
| Protocol | VER, NETVER, LIST UPS/VAR/RW/CMD/CLIENT, GET VAR/DESC/CMDDESC/UPSDESC/NUMLOGINS, USERNAME/PASSWORD, LOGIN, LOGOUT, SET VAR, INSTCMD with value | VER, NETVER, LIST UPS/VAR/CMD, GET VAR/DESC, USERNAME/PASSWORD, LOGIN, LOGOUT |
| TLS | STARTTLS plus SHA-256 pinning | None |
| Cancellation | Cancelling mid-reply marks the connection faulted | Cancelling closes the socket without raising `ConnectionLost` |
| Timeouts | Separate connect and command timeouts; lock wait not covered (fixed in a4) | One timeout covering lock wait and request |
| Connection model | Static `ConnectAsync` factory, immutable options; faulted means dispose and reconnect | Instance connect/disconnect plus a `ConnectionLost` event |
| Errors | `NutException.Code`; server-unknown codes (`Unknown`) kept apart from client-side `ProtocolViolation`; `Enum.IsDefined` guard | `Unrecognized` covers both |
| Parsing | Quotes and escapes; `""` gives an empty token; CR/LF in arguments rejected; malformed list lines dropped | Same tokenizer; CR/LF not rejected; malformed lines throw; 64 KiB cap |
| Tests (at the time) | 25 methods, 4 for TLS, against a fake upsd | 46, including timeout, cancellation and overlong lines |
| Dependencies | None | Logging.Abstractions; shares an assembly with SQLite and ProtectedData |

**Options weighed**
- **Switch to Coco.Nut's client:** advised against. We'd lose STARTTLS and pinning, SET VAR, INSTCMD, LIST RW and CLIENT, and the CR/LF guard. It isn't packaged, and it's a three-month-old, mostly AI-written proof of concept. (Release: No.)
- **Publish ours as a shared library:** worth doing. No dependencies, no Windows-only code, and exactly what Coco.Nut's roadmap postpones. Sebastian designed `INutClient` to be "extracted into / replaced by" a library later. The dormant `NUTDotNetClient` ID (about 49k downloads) could be handed over if gbakeman agrees. Costs: a stable API and semver, a neutral name, an adapter for the different connection model, more cross-platform CI.
- **Keep separate:** lowest overhead, but both projects keep fixing the same parsing bugs.
- **Recommended:** keep separate now, move towards a shared package. Contacting upstream is the owner's call (PLAN.md open decision 3).

**Borrowed from preMain** (all done in a3 or a4 unless noted)
- Cap line length on reads (a4).
- Let the timeout cover the lock wait (a4).
- Isolate exceptions per event subscriber (a3).
- Detect a clock gap and reconnect (a3).
- Retry DATA-STALE briefly (a3).
- Inject the client through `Func<INutClient>` to test the monitor with a fake (not tracked).
- Read NETVER as well as VER (not tracked).
- An AES key-file secret store for Linux/macOS, only if we ever go cross-platform (No).

**Bugs found in preMain, to report to its author** (not verified against a real upsd where noted)
- `QuoteArgument` doesn't reject line breaks, so `\n` in a username, password or UPS name injects a second command.
- `MapErrorCode` uses `Enum.TryParse` without `IsDefined`, so `ERR 3` becomes `VarNotSupported` and `ERR 999` an undefined enum value.
- The monitor always sends LOGIN, and any NUT error stops monitoring for good. Anonymous users and users without the upsmon role are expected to be refused LOGIN, which would break its own README's QNAP advice to leave login empty. Not verified.
- The same `Dispose` race we had: `DisposeAsync` disposes `_sendLock` while callers may wait on it.

## Other Windows NUT clients

Star counts and dates as of 2026-12-02.

| Project | Stack | Service or tray | Last release / push | Maintained? | License | Stars | Notable |
|---|---|---|---|---|---|---|---|
| [nutdotnet/WinNUT-Client](https://github.com/nutdotnet/WinNUT-Client) | VB.NET WinForms | Tray | Stable v2.2.8719 (2023-11-15); pre-release v2.3.9492 (2025-12-27); push 2026-04-25 | Slowly | GPL-3.0 | 460 | No service mode (#46), no scripts (#92) |
| [gawindx/WinNUT-Client](https://github.com/gawindx/WinNUT-Client) | VB.NET | Tray | v2.0.7722 (2021-02) | Archived Feb 2025 | GPL-3.0 | 489 | Still what most guides point to. Can read v1.x config files. |
| [AslanCore/UPS-Hub](https://github.com/AslanCore/UPS-Hub) | C# .NET 10, Avalonia | Tray | v0.6.2 (2026-11-01) | Yes, created Nov 2026 | GPL-3.0-or-later | 2 | **Closest competitor.** Several servers and UPSes, LAN discovery, setup wizard, experimental direct USB (a port of `usbhid-ups`), WinNUT import, signed self-update, `--demo`. Unsigned builds; tells users to click through SmartScreen. Calls itself the successor to WinNUT-Client. |
| [RikoDEV/WinNutCPlus](https://github.com/RikoDEV/WinNutCPlus) | C# .NET 8, Avalonia | Tray | v1.0.7 (2026-09-14) | New | GPL-3.0 | 1 | WinNUT rewrite: 8 languages, x64 and ARM64 installers, reconnect after sleep, built-in updater, automatic settings import |
| [tatsuyakari1203/WinNUT-Rust-Client](https://github.com/tatsuyakari1203/WinNUT-Rust-Client), fork [ppundsh/WinNUT-Client-RS](https://github.com/ppundsh/WinNUT-Client-RS) | Tauri, Rust + React | Tray | v0.1.8 (2026-01-01); fork v0.1.11 (2026-11-22) | Original quiet; fork active | MIT | 8 / 0 | Zoomable history charts, INSTCMD (battery test, beeper), themes, MSI |
| [MysteryDove/Electron_Easy_UPS_Client](https://github.com/MysteryDove/Electron_Easy_UPS_Client) | Electron + React + DuckDB | Tray | v2.0.0 (2026-05-08) | Yes | GPL-2.0 | 10 | Wizard that sets up and manages local NUT processes (SNMP-based components), telemetry history, trend charts, alerts, 22 languages |
| [hartez/WinNUT-Service](https://github.com/hartez/WinNUT-Service) | C#, NUT.Net library | Service + tray GUI | No release; push 2026-11-10 | Yes | MIT | 2 | Shuts down on charge/runtime; the tray GUI can delay the shutdown |
| [nslythe/NUTService](https://github.com/nslythe/NUTService) | C# | Service | v1.0.0 (2022-12) | No | None | 11 | JSON config reloaded live, logs to the Event Log, acts on FSD or LB; includes a C# NUT client |
| [KD5RYN/nutclient](https://github.com/KD5RYN/nutclient) | C# .NET 8 | Service (Windows and Linux) | v1.5.1 (2026-04-13) | Yes | MIT | 2 | Timed shutdown after time on battery, runs a script, LOGIN, JSON status file |
| [travistodd099/nut-ups-monitor](https://github.com/travistodd099/nut-ups-monitor) | C# .NET 10 | Service | No release; push 2026-08-25 | New | MIT | 0 | STARTTLS, LOGIN, pre-shutdown hook, dry-run mode, Inno Setup installer |
| [NowhereRx7/nutwinsvc](https://github.com/NowhereRx7/nutwinsvc) | C# | Service | Push 2025-02 | Unclear | MIT | 0 | Minimal |
| [CapSpock/nut-windows-multi-ups-monitor](https://github.com/CapSpock/nut-windows-multi-ups-monitor) | VB.NET | Tray | 1.0.1 (2026-10-15) | New | MIT | 0 | Shutdown policy for redundant (dual-UPS) setups |
| [crazytiti/Windows-Nut](https://github.com/crazytiti/Windows-Nut) / [SourceForge winnutclient](https://sourceforge.net/projects/winnutclient/) | AutoIt | Tray | Push 2024-01 | No | GPL-2.0 | 15 | Remix of the 2006 client; a partial KNutClient port, abandoned since 2015 per the NUT projects page |
| [clayton256/nutclient](https://github.com/clayton256/nutclient) | C++ wxWidgets | Tray | Push 2022 | No | None | 0 | — |
| Original WinNUT (C), e.g. [Google Code export](https://github.com/thePeterPan/winnut) | C | Service-like | 2016 | Dead | — | 7 | Partial `upsmon` port; its site is defunct |
| [6XGate/ntUPSd](https://github.com/6XGate/ntUPSd) | C++ | Server, not a client | 2016 | Archived | MIT | 18 | upsd-compatible server |
| NUT-Monitor | Python/Qt | Desktop | Ships with NUT (since 2.4.1) | Not shipped in Windows builds ([nut#3052](https://github.com/networkupstools/nut/issues/3052)) | GPL | — | The official GUI |

- Five service-only projects (hartez, nslythe, KD5RYN, travistodd099, NowhereRx7) attack the same missing feature.
- **Linux-side benchmarks:** [Eneru](https://github.com/m4r1k/Eneru) (153 stars), [nutalert](https://github.com/rmfatemi/nutalert) (147), [nutwatch](https://github.com/JuanCF/nutwatch) (12). Multi-UPS policy, MQTT, Prometheus, alert channels. Eneru also does redundant-UPS policy (cited in PLAN.md for #90).
- **Other platforms** on the [NUT projects page](https://networkupstools.org/projects.html): KNutClient, walNUT (GNOME Shell), WMNut (0.72 released 2025-09-04), UPS Menu Bar (macOS), GKrellM NUT, KNutSetting. jNut 1.0, a Java client with full protocol support as of NUT 2.8.5, was released 2026-04-09 (1.1 on 2026-04-10).
- **Home Assistant's NUT integration** polls every 60 s by default and has no shutdown daemon of its own ([unstore.io overview](https://unstore.io/discover/best-apps-for-ups-monitoring-desktop/)).

### Commercial tools

| Tool | Features worth matching |
|---|---|
| [APC PowerChute Serial Shutdown](https://www.se.com/ae/en/product-range/137943580) | Event log, email, command files run as SYSTEM before shutdown ([APC FAQ](https://www.se.com/us/en/faqs/FAQ000260209/)), scheduled shutdown and restart |
| [CyberPower PowerPanel Personal](https://www.cyberpowersystems.com/product/software/power-panel-personal/powerpanel-personal-windows/) | Event log of battery transfers, email notifications |
| PowerPanel Business Edition | Management and Client tiers, OS shutdown, event log, email, SNMP traps |
| [Eaton IPP](https://www.eaton.com/content/dam/eaton/products/backup-power-ups-surge-it-power-distribution/au-products/ipp/IPP%20User%20Guide%20-%20Shutdown%20Controller.pdf) | A shutdown controller that relays alarms to other machines |

The pre-shutdown command in b2 copies PowerChute's command file.

### Features users ask for, across all clients

| Feature | Evidence | Who has it | Release |
|---|---|---|---|
| Windows service, works with nobody logged in | [gawindx#42](https://github.com/gawindx/WinNUT-Client/issues/42) (many +1s), #46, disc. #161 | Official NUT (no GUI), five service-only projects | b1 |
| Custom actions and scripts | #92, [gawindx#104](https://github.com/gawindx/WinNUT-Client/issues/104), disc. #236 | PowerChute command files, NUT NOTIFYCMD, KD5RYN, travistodd | b2 |
| Shut down after N minutes on battery | Disc. #158, #146, #240; tracked under #92. The #55 user had the old WinNUT shut down "once the UPS is on battery for 2 minutes". | KD5RYN | a3 |
| History and outage log | #245 | Rust client, Electron client, PowerChute, PowerPanel | b2 |
| Settings export between PCs | [gawindx#176](https://github.com/gawindx/WinNUT-Client/issues/176), #121 | — | 3.0 |
| Email and other notifications | Commercial tools; attempted with official NUT ([nut#3208](https://github.com/networkupstools/nut/issues/3208)). Few direct requests in Windows-client trackers. | PowerPanel, PowerChute | b2 |
| INSTCMD UI (battery test, beeper) | No explicit requests found | Rust client | Later |
| Discovery and setup wizard | First-run friction in disc. #213 | UPS-Hub, Electron client | Later |
| Dark theme | Disc. #210 | — | a1 |
| Multi-UPS redundancy policy | #90 | CapSpock, Eneru | 3.0 |

### Common pain points with existing clients

- **Reconnect after sleep or network loss:** #162 (41 comments; Synology may reject a client that drops without LOGOUT), [gawindx#16](https://github.com/gawindx/WinNUT-Client/issues/16) (69 comments), #223, #233, [gawindx#57](https://github.com/gawindx/WinNUT-Client/issues/57).
- **Crashes or wrong shutdowns on missing or odd values:** DATA-STALE (#21), FormatException (#123, #129), immediate shutdown on "Unavailable" runtime (#195), gauge clamping (#136).
- **Wrong wattage or voltage:** #41, #73, #239.
- **Synology/QNAP auth and allow-list confusion:** [gawindx#47](https://github.com/gawindx/WinNUT-Client/issues/47) (100 comments), [Netgate](https://forum.netgate.com/post/1074767), #96.
- **Antivirus flags on unsigned builds:** disc. #143, #84, [gawindx#12](https://github.com/gawindx/WinNUT-Client/issues/12).
- **Settings fragility:** #224, the WMI ProcessorID problem (#1), .NET Framework 4.8 on Server 2019 (disc. #209).
- **No safe way to test shutdown, triggers too coarse:** [Unraid thread](https://forums.unraid.net/topic/94214-simple-guide-to-setup-ups-with-nut-unraid-master-and-windows-clients/).

### Where WinNUT-ng stands out

- **Service plus tray, done properly.** No maintained GUI client has it, and official NUT has the service without the UX (b1).
- STARTTLS with certificate pinning, several UPSes, the native WPF Fluent UI, and ARM64 builds (a1).
- Test mode for shutdown (a1); actions should honour it too (b2).
- Per-UPS policy (3.0).
- UPS-Hub (.NET 10, similar scope, discovery and USB) and WinNutCPlus (Avalonia, ARM64) are the new rivals.

## Official NUT for Windows

| Version | Date | Windows status |
|---|---|---|
| v2.6.5-8-Windows | — | Pre-release "published more as a proof of concept", cross-built on Ubuntu. The last MSI is [2.6.5-6](https://www.networkupstools.org/package/windows/NUT-Installer-2.6.5-6.msi). |
| v2.8.0 | 2022-04-26 | — |
| v2.8.0-Windows | 2022-09 | Pre-release, "Caveat emptor!"; mingw on Linux or MSYS2 on Windows; no Visual Studio builds |
| — | 2022-08-18 | Regular Windows CI builds on AppVeyor (MSYS2/MinGW x64) |
| — | 2022-09-03 | NUT for Windows merged into the main codebase; MSI delivery still needed community work |
| v2.8.1 | — | "NUT for Windows is back!" USB HID may need a low-level driver; parts of serial drivers ifdef-ed away; libgd/cgi, snmp and neon/xml inconsistent |
| v2.8.2 | — | "Windows portability where possible/easy"; brought in nutconf |
| v2.8.3 | 2025-04-21 | A Windows 7z build attached "in lieu of a real installer so far"; `nut.exe` more helpful on the command line. Known-incomplete code marked `NUT_WIN32_INCOMPLETE`. Its clock-jump handling is POSIX-only. |
| v2.8.4 | 2025-08-08 | No Windows items |
| **v2.8.5** | 2026-04-07 per [networkupstools.org](https://networkupstools.org/) (the [GitHub release](https://github.com/networkupstools/nut/releases) shows 3 April) | `NUT-for-Windows-x86_64-RELEASE-2.8.5.7z` plus a `-fixNSS` respin: the first archive lacked the NSS DLLs, so `upsmon` would not start. "Multiple mishaps fixed about service startup, especially on Windows." |

**2.8.5 Windows details** ([release notes](https://networkupstools.org/source/2.8/new-2.8.5.txt))
- `nut.exe` gained `status` and `restart`, debug logging for service operations, a service description, and `-U` stops the service first (PR #3235).
- Ctrl+C after `nut.exe -N` stops the daemons; console close events are ignored (#3312).
- `WSAStartup()` once per program (PR #3237); `upsd.exe` `LISTEN *` fixed.
- Relative and limited UNC path detection revised (#3207, #3063, #3065, #3219).
- An experimental, read-only `winhid` backend for `usbhid-ups` uses the Windows HID API, so no WinUSB or Zadig; feature-report writes aren't implemented, so `setvar`/`instcmd` may not work (PR #3335).
- A `libupsclient` API reports whether a build uses none, OpenSSL or NSS (PR #3330).
- IIS as a CGI web server is documented.

**Service mode** ([wiki](https://github.com/networkupstools/nut/wiki/NUT-for-Windows), last edited 2026-02-25)
- `nut.exe` registers a "Network UPS Tools" service, modernised in PR #2446 and later.
- Coarse modes: `netclient` runs `upsmon` alone; `netserver` runs driver, upsd and upsmon.
- Users run it in production for FSD-driven shutdown of secondaries ([nut#3084](https://github.com/networkupstools/nut/issues/3084)). The wiki also says the author knows of no reports, good or bad, of the full stack doing shutdowns on Windows alone.

**What is missing**
- No installer: it "was not revived yet". Users build from source or take AppVeyor archives. Unpacked archives are about 1 GB.
- USB needs libusb changes (Zadig) so NUT, not the stock "HID Battery" driver, gets the device.
- The wiki lists installer, service integration, privileges and shutdown handling as unfinished.
- No GUI or tray: NUT-Monitor isn't delivered for Windows ([nut#3052](https://github.com/networkupstools/nut/issues/3052)).
- No suspend or hibernate handling in `upsmon` ([nut#2601](https://github.com/networkupstools/nut/issues/2601)).
- **The service can start before the network is up and then trigger a shutdown ([nut#3286](https://github.com/networkupstools/nut/issues/3286)).** b1 answers this with delayed auto-start, a network dependency, and waiting for valid data before deciding.
- `nut.exe` keeps relaunching drivers ([nut#3818](https://github.com/networkupstools/nut/issues/3818)).
- `upsmon` refused to connect without SSL until the respin ([nut#3420](https://github.com/networkupstools/nut/issues/3420)).
- Email notification scripts are hard to get working ([nut#3208](https://github.com/networkupstools/nut/issues/3208)).
- Firewall and antivirus trouble when exposing a Windows upsd.
- Everything is hand-edited `.conf` files.

**Conclusion:** official NUT works for experts, but nobody serves "service plus GUI" on Windows. That is the clearest gap in the field (b1).

## NUT protocol and upsmon behaviour

| Topic | Finding | Source | Release |
|---|---|---|---|
| Protocol | NUT's network protocol is [RFC 9271](https://www.rfc-editor.org/rfc/rfc9271). NUT 2.8.5 has drivers for 197 manufacturers and 1,400+ models. Default port 3493/tcp; upsd listens on localhost only until `LISTEN` is set in `upsd.conf`. | unstore.io overview, NUT docs via web search | — |
| LOGIN | Only needed to coordinate shutdown with the primary; not needed to read data. Send it only when the user asks. | [Protocol manual](https://networkupstools.org/docs/developer-guide.chunked/ar01s09.html#_login), #106 | a1 (optional LOGIN) |
| LOGIN refusal | Anonymous users, or users without the upsmon role, are expected to be refused LOGIN. Not verified on a real upsd. | Coco.Nut review | — |
| VER / NETVER | Standard upsd 2.8.1 replies to VER and NETVER with bare data, no `OK`, and NETVER 1.3 (also true for 2.8.0, the maintainer believes). Treat both as optional: Synology denied VER after resume (#162). Synology reports NETVER 1.2. | #239, #162, #79, #184 | a1 |
| DEADTIME | upsmon treats a UPS as critical if it was on battery and its server stops answering. WinNUT has no fail-safe (maintainer, disc. #240). The maintainer noted upsmon's "stale" is about upsmon's link to the server, separate from the server's own stale flag. | [upsmon.conf](https://networkupstools.org/docs/man/upsmon.conf.html), disc. #240 | a3, off by default |
| FSD | The FSD flag can outlive a power return: `OL CHRG LB` plus FSD shut a laptop down again on every boot, even with "follow FSD" off. Honour "follow FSD" strictly; ignore an FSD already set while on mains at connect. | #55, PR #57, PR #71 | a3 |
| Status flags | Keep flags bitwise: non-power-of-2 enum values meant FSD transitions were never seen. ALARM was added in PR #137. | PR #71, PR #137 | a1 |
| LB | The UPS's low-battery flag is a shutdown trigger. In WinNUT-ng, LB and FSD can't be cancelled. | CHANGELOG | a1, a3 |
| When limits apply | Upstream evaluates charge and runtime limits only while on battery. | Disc. #158, #240 | a1 |
| DATA-STALE | `ERR DATA-STALE` on `ups.mfr` crashed 2.x during connect (#21). Upstream PR #25 retries 3 times then falls back. Coco.Nut retries up to 3 times. WinNUT-ng retries for up to 2 s, then marks data stale. | #21, PR #25, preMain | a3 |
| Missing variables | A missing runtime must never count as "below the limit"; 0 should mean "off" (#195). Show "N/A", not a fake value. Fallback lists help (`ups.mfr` → `device.mfr`, PR #215). Compare GET VAR with LIST VAR: #184 logged "battery.charge is not supported" while LIST VAR showed 85. | #195, #116, #136, #197, PR #215, #184 | a1, a3 |
| Power estimate (2.x) | `ups.realpower.nominal`×load, else `ups.power.nominal`×load×0.6, else `ups.current.nominal` (default 1)×`input.voltage`×0.95×0.6. Users rejected the fixed power factor. Prefer `ups.realpower` (Eaton Ellipse ECO 1600, checked with a clamp meter) and `output.realpower` over `output.power` (Huawei UPS2000A). Round to 1–2 decimals. | #41, #150 | a1, 3.0 (overrides) |
| Clock jumps | Windows doesn't always send Resume (#162 had Suspend without Resume). Detect a late poll and reconnect. WinNUT-ng reconnects when a poll is more than 30 s late. | #27, #162, preMain | a3 |
| Dead links | A link lost without a FIN went unnoticed (#223). Use read timeouts or keepalive, not events. Upstream's connect takes about 30 s to time out and froze the UI (#237). | #223, #237 | a1 |
| Driver restart | After `systemctl restart nut-driver`, model and power vanished until a manual reconnect. Re-read product info periodically or after DATA-STALE clears. | #117 | — |
| Reply size | Coco.Nut caps lines at 64 KiB. WinNUT-ng drops the connection on a line over 8,192 characters or a list over 10,000 items. | preMain, CHANGELOG | a4 |
| STARTTLS | WinNUT-ng has STARTTLS with SHA-256 pinning; Coco.Nut, NUT.Net (#15 open) and most other clients don't. travistodd099's service has STARTTLS. | Client survey | a1, pin fix a3 |
| Command injection | Reject CR/LF in arguments, or a value carries a second command. | Coco.Nut review | a1 |

## Server, NAS and device quirks

### Synology DSM

- Ships an old upsd: `driver.version: DSM7-2-1-NewModel-repack-64570-230831`, `VER: DSM7-1-1-42930-workplus-...`, NETVER 1.2 (#79, #184). A DS923+ user calls it "12 years old" and says Synology won't update it (disc. #222).
- Has a client allow list, "Permitted DiskStation Devices". Clients not on it get ACCESS-DENIED (#96). WinNUT-ng's ACCESS-DENIED error now names the list (a3).
- Returns ACCESS-DENIED on `LOGOUT` (#80, #82; hardened in PRs #86, #88) and INVALID-ARGUMENT on `LOGIN` (#79).
- Denied `VER` after resume (#162), and may reject a client that dropped without LOGOUT.
- The UPS name must be `ups`, lowercase (#14). WinNUT-ng's UNKNOWN-UPS error mentions it (a3).
- DSM 7.2 with a CyberPower RMCARD205 exposes no input/output voltage or load (#126).
- OverflowException on odd battery values (#129).
- A CyberPower CP1300EPFCLCD on DSM showed `output.voltage` 270.0 V with `input.voltage` 238.0 V, `ups.realpower.nominal` 780, `battery.voltage` 24.0 (#184).
- A user's tests (disc. #240): enabling WOL on the NAS also forces restart on power return; the NAS server was set to safe mode after 20 s.
- Synoforum guide setup: host = NAS IP, port 3493, UPS name `ups`, default credentials `monuser`/`secret` (or custom ones from `upsd.users`).

### UniFi UPS Tower (#239)

- Built-in upsd on the UPS, port 3493. `ups.model` is `TOWER_1000VA_120V`, `ups.mfr` Ubiquiti. The UPS name is the UniFi "ID/Hostname", e.g. `upstower`.
- **Anonymous `LIST UPS` returns `BEGIN LIST UPS` and nothing else**: no entries, no `END`. It completes only after USERNAME/PASSWORD/LOGIN. The same was reported against Home Assistant's NUT integration (issue #154469). WinNUT-ng's Discover and Test connection log in first, and a list that never ends says to enter credentials (a3).
- VER replies `upsd`; NETVER replies `OK 1`, not a bare value.
- Truncated replies mid-session caused IndexOutOfRangeException in 2.x.
- Stale sessions: the UPS kept listing the PC as connected for several minutes, so a reconnect's LOGIN failed with "already logged in", and 2.x then crashed in `UPSReady()`. Treat it as non-fatal, or reconnect without LOGIN. Workaround: turn off auto-reconnect.
- The Unraid `desertwitch/NUT-unRAID` plugin stayed stable on the same UPS at the same time.
- On 2.3 the user lost voltages, charge and load that 2.2 had shown, because v2.3.8824 reports unavailable variables as out-of-range values.

### Other servers

| Server | Quirk | Source |
|---|---|---|
| Asustor | UPS name is `asustor`. One user got "Unknown command" to `VER` and `LIST UPS`; unresolved, possibly a setup mistake. | #73 |
| QNAP | Its FAQ recommends WinNUT-Client for Windows; auth and allow-list confusion is common. | [QNAP FAQ](https://www.qnap.com/en/how-to/faq/con_show.php?cid=1273), gawindx#47 |
| OPNsense | Endless reconnect, INVALID-ARGUMENT, FormatException | #128 |
| pfSense NUT plugin | Connection failures | #68 |
| NUT for Windows 2.6.5 | LOGIN returns INVALID-ARGUMENT to 2.2; 2.3.8988 works | Disc. #186 |
| Unraid NUT 2.8.1 | Eaton 9E2000i has no `battery.voltage` | #136 |

### Devices

| Device or driver | Quirk | Source | Release |
|---|---|---|---|
| CyberPower `usbhid-ups` | Wrong `output.voltage`: 137 V instead of ~121 V on a CP1500PFCLCD; 270 V on a 230 V CP1300EPFCLCD. Fixed in NUT (PRs 2718 and 1245, per #101); Synology doesn't update. | #101, #184 | — |
| `blazer_usb` (PowerShield RT2000) | No `battery.runtime`; `nutdrv_qx` provides it | #157 | a3 (time on battery) |
| `blazer_usb` 2000VA | Only `ups.load`, `input.current.nominal`, `input.voltage.nominal` | #41 | a1 |
| Eaton 9E2000i, Powercom BNT-800AP, Eaton 3S 700B via Synology | No `battery.voltage` | #136 | 3.0 (voltage limits) |
| Tripp Lite SU2200RTXL2UA | Empty `battery.voltage.nominal` | #4 | — |
| APC BX2200MI | 0 % load below about 5 % | #122 | — |
| Huawei UPS2000A (`huawei-ups2000`) | Use `output.realpower` (active), not `output.power` (apparent); `battery.voltage` 54.4 | #150 | a1 |
| CPS OR2200PFCRT2U | `ups.realpower.nominal` 516 W on a ~1320 W unit | #120 | 3.0 |
| Eaton Ellipse ECO 1600 | `ups.realpower` correct, checked with a clamp meter | #41 | a1 |

## Windows integration findings

| Finding | Source | Release |
|---|---|---|
| NotifyIcon text over 63 characters threw with German strings. WinNUT-ng cuts tray text to the shell limit (127 characters, `TrayIconService.cs:37`). | #3, #5, gawindx#74, #81 | a1 |
| Hibernate hung because `SetSystemPowerState` was passed booleans. | #2 | a1 |
| Copying under RDP/RustDesk threw `0x800401D0` (clipboard locked). | #198 | a3 |
| Toasts listed several times because portable and MSI builds used different app IDs. Keep one AUMID. | #232 | a1 |
| The MSI left an older AGauge.dll because the new one had a lower file version. Watch component versions in upgrades. | #167 | a1, a2 |
| The Run key kept a stale path from an earlier install. Rewrite it on every start. | #67 | a3 |
| Settings ≤2.2 in HKCU registry; 2.3+ in `%LOCALAPPDATA%\NUTDotNet\WinNUT-Client.exe_Url_*\<version>\user.config`. Import both. | PRs #114, #140, disc. #206 | a1, a3 |
| Culture-formatted dates in settings (`"LastDateVerification": "06.08.2022 21:22:48"`; a yyyy-MM-dd short date crashed) and `Delay: 0` (a timer interval of 0 threw). | #78, #35 | a1 |
| Parse every NUT value with the invariant culture. FormatException parsing a decimal as Int32 under a Czech locale; Double.Parse failures. | #123, #128, #45 | a1 |
| WMI ProcessorID crypto failed; replaced by DPAPI. DPAPI then fails on another machine or profile. A service needs DPAPI `LocalMachine` scope. | #1, PR #49, #224 | a1, b1, 3.0 |
| A GUI app run under NSSM must run as the user whose settings exist. | #46, disc. #161 | b1 |
| .NET Framework 4.8 does install on Server 2019. WinNUT-ng is self-contained, so needs no .NET install. | Disc. #209 | a1 |
| Windows 11 KB5050009 (2025-01) left the 2.3.8892 window blank. | Disc. #206 | — |
| Toasts need Windows 10.0.18362 or later; 2.3.8988 logged "Not Available" on 6.1.7601. | Disc. #186 log | — |

## Distribution: WinGet, code signing, install guides

### WinGet

- `winget install` delivers gawindx's 2.0.7722.30975, not a nutdotnet build (disc. #213, 2025-06-22).
- Someone added it in a one-off commit and has kept the package data without updating the version ([winget-pkgs commit](https://github.com/microsoft/winget-pkgs/commit/339a0f2cdc8190d53dfd45535e024630bc726c6b)). UniGet UI shows the same package.
- The maintainer: "WinNUT doesn't have an official WinGet distribution", and "It would be nice to setup WinGet as a distribution source at some point."
- **Plan:** publish a WinNUT-ng package with a manifest submitted from CI (Dist).

### Code signing and SmartScreen

| Finding | Source |
|---|---|
| Unsigned builds get Defender and SmartScreen warnings; users report false positives. | Disc. #143, #179, #206; #84; gawindx#12 |
| #84 (2023-03, open): a developer offered to sign general releases with his own EV certificate, which would mean manual signing. | #84 |
| The maintainer (2025-02-03): "Defender warning is normal for now"; hopes to sign "with... something", which "may or may not make Defender happy". | Disc. #206 |
| Most competitors are unsigned. UPS-Hub tells users to click through SmartScreen. | Client survey |
| **Decision (2026-12-01):** WinNUT-ng stays unsigned. Azure Artifact Signing and SignPath were tried on other projects and weren't viable. | Owner |
| Instead, the README explains getting past "Windows protected your PC" (More info, check the file name, Run anyway) and checking the SHA-256 against the release notes (a3). | README, CHANGELOG |

Release: No (signing); a3 (README note).

### Install guides and visibility

| Guide | Date | Recommends | Notes |
|---|---|---|---|
| [Synoforum: Windows NUT client incl. GUI](https://www.synoforum.com/resources/windows-nut-client-incl-gui-network-ups.158/) | 2021-12-16, review 2023-01-03 | gawindx WinNUT-Client, "LATEST" release, `WinNUT-Setup.msi` | GUI app, not official NUT. Settings listed under Synology above. |
| [Unraid: simple guide, Unraid master and Windows clients](https://forums.unraid.net/topic/94214-simple-guide-to-setup-ups-with-nut-unraid-master-and-windows-clients/) | 2020-07-01 | winNUT 2.0.0.4a; apcupsd for Windows as an alternative | Official NUT binaries hard to set up; other clients "deprecated or abandoned"; "access denied" fixed by changing credentials; the winNUT service needs admin setup; no battery-level or runtime trigger; no easy way to test shutdown; shutdown notices not sent when a pfSense VM shuts down (2024-12-15). No reconnect problems reported. |
| [QNAP FAQ](https://www.qnap.com/en/how-to/faq/con_show.php?cid=1273) | — | WinNUT-Client | Localised in pt-BR, ja, pl, cs, hu |

- Users still find the 2021 builds first (#91, disc. #158). The #158 user posted a pointer on the Synology forum.
- **Plan (Dist):** once in beta, ask the Synoforum and Unraid guide authors to mention WinNUT-ng. Add a README note that WinNUT-ng is independent, since "WinNUT" is the upstream brand.
- **License note:** GPL-3 obligations apply only to what is copied (VB code, translation XLF/CSV strings, the mascot or icons). Staying GPL-3.0-or-later keeps upstream translations borrowable.

## Languages and translation

### Current languages

- WinNUT-ng ships 7: en, de, fr, ru, uk, zh-CN, zh-TW. Upstream has exactly the same set (`.resx` and `MultilingualResources/*.xlf` for de-DE, fr-FR, ru-RU, uk-UA, zh-CN, zh-TW in `upstream\WinNUT_V2\WinNUT-Client\`). Ukrainian came in through [PR #160](https://github.com/nutdotnet/WinNUT-Client/pull/160).
- Coco.Nut preMain has the same 7, in `src/CocoNut.Localization/Strings.*.resx`.
- None of the 49 active forks of nutdotnet or gawindx adds another language.
- WinNUT-ng's six translations were machine-drafted for alpha.1, and the alpha.3 strings were written by the same process. All need native review.
- The English source is 229 keys, about 1,005 words.
- Measured length growth against English: about 1.25× on average for German and French, up to 3.2× on short labels; Russian 1.18×.

### Requests and offers for new languages

Only three were found.

| Language | Where | What |
|---|---|---|
| Arabic | [#246](https://github.com/nutdotnet/WinNUT-Client/issues/246), 2026-11-24 | A volunteer offers a translation and asks whether right-to-left layout is wanted |
| Italian | [gawindx#92](https://github.com/gawindx/WinNUT-Client/issues/92), open | Request with a community-drafted gist |
| Spanish | [gawindx PR #115](https://github.com/gawindx/WinNUT-Client/pull/115) | A contributed es-ES CSV, never merged |

### Quality and choice complaints

- Users called the German translation poor and asked to choose the language themselves: [gawindx#134](https://github.com/gawindx/WinNUT-Client/issues/134), [gawindx#175](https://github.com/gawindx/WinNUT-Client/issues/175), [#118](https://github.com/nutdotnet/WinNUT-Client/issues/118).
- Translators asked for context comments: [#31](https://github.com/nutdotnet/WinNUT-Client/issues/31).
- German tray text broke the tray length limit: [gawindx#74](https://github.com/gawindx/WinNUT-Client/issues/74), [#81](https://github.com/gawindx/WinNUT-Client/issues/81), #3, #5.
- Untranslated strings in the tray menu: #32.
- Translation building is manual (#58), and the toolkit is deprecated (#226).

### Where users come from

From a scan of about 2,000 issue, discussion and comment texts in both upstream repos, looking for stack traces in the user's Windows language and for non-English text:

| Language | Threads | Examples |
|---|---|---|
| German | about 10 | [#128](https://github.com/nutdotnet/WinNUT-Client/issues/128), [disc. #216](https://github.com/nutdotnet/WinNUT-Client/discussions/216) |
| Chinese | about 9 | [#129](https://github.com/nutdotnet/WinNUT-Client/issues/129) |
| French | about 6 | |
| Russian | 3 | |
| Czech | 1 user | [#13](https://github.com/nutdotnet/WinNUT-Client/issues/13), [#14](https://github.com/nutdotnet/WinNUT-Client/issues/14) |
| Spanish, Italian, Portuguese, Polish, Japanese, Korean, Dutch, Turkish | none | |

### Proxies for the wider user base

- **Synology DSM** ships 21 languages: cs, da, nl, en, fr, de, hu, it, ja, ko, nb, pl, pt-BR, pt-PT, ru, zh-Hans, es, sv, zh-Hant, tr, th ([DSM 7.4 spec](https://www.synology.com/en-us/dsm/7.4/software_spec/dsm_overview)). Not Arabic, Hebrew, Persian, Vietnamese or Indonesian.
- **QNAP's FAQ** that recommends WinNUT is localised: [en](https://www.qnap.com/en/how-to/faq/con_show.php?cid=1273), [pt-br](https://www.qnap.com/pt-br/how-to/faq/con_show.php?cid=1273), [ja-jp](https://www.qnap.com/ja-jp/how-to/faq/con_show.php?cid=1273), [pl-pl](https://www.qnap.com/pl-pl/how-to/faq/con_show.php?cid=1273), [cs-cz](https://www.qnap.com/cs-cz/how-to/faq/con_show.php?cid=1273), [hu-hu](https://www.qnap.com/hu-hu/how-to/faq/con_show.php?cid=1273).
- **NUT's docs** are English only, but link community guides in French, Spanish, Romanian and Korean ([NUT docs](https://networkupstools.org/documentation.html)).
- **Windows display-language share:** not found. Microsoft and StatCounter publish nothing usable.
- **[Steam survey](https://store.steampowered.com/hwsurvey/)**, client language, November 2026, as a proxy:

| Language | Share | Language | Share | Language | Share |
|---|---|---|---|---|---|
| zh-Hans | 21.9 % | ko | 1.30 % | hu | 0.38 % |
| ru | 10.2 % | tr | 1.28 % | sv | 0.27 % |
| es-ES | 4.68 % | zh-Hant | 1.27 % | nl | 0.26 % |
| pt-BR | 4.34 % | es-LatAm | 0.86 % | vi | 0.21 % |
| de | 2.89 % | th | 0.85 % | id | 0.17 % |
| fr | 2.44 % | uk | 0.77 % | ar | 0.00 % |
| ja | 2.27 % | it | 0.66 % | he, fa | not listed |
| pl | 1.78 % | cs | 0.59 % | | |

### Ranked candidates

| # | Language | Code | Evidence | Effort and risk |
|---|---|---|---|---|
| 1 | Spanish | `es` | Contributed CSV (gawindx PR #115); Steam about 5.5 % (es-ES + es-LatAm); DSM | Low. Plural forms one/many/other ([CLDR](https://www.unicode.org/cldr/charts/latest/supplemental/language_plural_rules.html)) |
| 2 | Portuguese (Brazil) | `pt-BR` | Steam 4.34 %; DSM; QNAP pt-br | Low |
| 3 | Italian | `it` | Request and gist (gawindx#92); DSM | Low |
| 4 | Polish | `pl` | Steam 1.78 %; DSM; QNAP pl-pl | Low to medium. 4 plural forms, so `{0} variables` needs rephrasing |
| 5 | Japanese | `ja` | Steam 2.27 %; DSM; QNAP ja-jp | Medium. Needs `Language` set, or Japanese can render with Chinese glyph shapes |
| 6 | Korean | `ko` | Steam 1.30 %; DSM; Korean guide linked from NUT docs | Low to medium. Font fallback (Malgun Gothic) |
| 7 | Arabic | `ar` | Native volunteer (#246); Steam about 0 %; not in DSM | High. Right-to-left, 6 plural forms, digit shaping |
| 8 | Czech | `cs` | One Czech-Windows user (#13, #14); Steam 0.59 %; DSM; QNAP cs-cz | Low to medium. 4 plural forms |
| 9 | Turkish | `tr` | Steam 1.28 %; DSM | Low. No culture-sensitive casing in `src/`, so the dotted-i problem doesn't arise |
| 10 | Dutch, Hungarian, Swedish, Thai | `nl`, `hu`, `sv`, `th` | DSM; Steam 0.26–0.85 %; QNAP hu-hu | Low. Hungarian runs long; Thai is a complex script |
| 11 | Vietnamese, Indonesian | `vi`, `id` | Steam about 0.2 %; not in DSM; no requests | Low |
| 12 | Hebrew, Persian | `he`, `fa` | No demand found | High (right-to-left) |

**Effort:** half a day to a day of native translation or review per language. This is an estimate, not sourced.

### Next languages (the plan)

| Wave | Languages | Why |
|---|---|---|
| 1 | **es, pt-BR, it, pl, ja** | es and it have earlier community translations; their authors could be invited to review. es, pt-BR and pl are the largest Latin-script groups in the proxies. ja is the largest CJK group we don't cover. All cheap except ja, which needs fix 2 below. |
| 1+ | **ko** | If a reviewer turns up. Needs fix 2. |
| 2 | **ar** | A volunteer exists, but right-to-left work comes first. Answer #246 now and say so. |
| Later, on request | cs, tr, nl, hu, sv, th, vi, id | Low demand; most are cheap |
| Not planned | he, fa | No demand, and right-to-left |

### Fix first, before adding any language

1. **Neutral culture names.** .NET falls back from a specific culture to its parent, so files named `de-DE`, `fr-FR` and so on leave Windows set to de-AT, de-CH, fr-CA or zh-HK in English. Rename to `de`, `fr`, `ru`, `uk`, `zh-Hans`, `zh-Hant`; add new ones as neutral cultures (`es`, `it`, `pl`, `ja`), except `pt-BR`. Map existing `language` settings that hold old names.
2. **Set WPF's `Language` from the UI culture.** `App.ApplyLanguage` (App.xaml.cs:96–112) sets only `CurrentUICulture`, so WPF picks fonts and digit shaping as if the text were en-US. Microsoft ties CJK font fallback to `xml:lang` ([KB3079225](https://support.microsoft.com/en-us/help/3079225), [FontFamilyMap.Language](https://learn.microsoft.com/de-de/dotnet/api/system.windows.media.fontfamilymap.language)). Affects ja and ko, and probably zh-TW already.
3. **Stop building sentences from translated parts.** `Event_Executing` and `Event_TestModeExecuted` insert a translated action name into a sentence (AppController.cs:324, 330), which breaks case and gender in pl, cs and ar. Use one full sentence per action. Rephrase `Variables_Count` as "Variables: {0}", as ru and uk already do.
4. **Pseudo-localisation pass** (+40 % length, accented characters, bracketed strings) against the fixed widths:
   - the Settings nav column (240 px)
   - the dashboard's left column (300 px)
   - the Variables window's DataGrid columns (240/200 px)
   - the non-resizable countdown window (520 px)
5. **Translator context** (#31): one comment per key, especially "Close" and other short labels. The JSON files can't hold comments, so use a side file or Weblate's annotations (unverified).
6. **Native review of the existing six,** German first (gawindx#134).
7. **Language picker:** it exists ("System" plus each language, SettingsViewModel.cs:83). Add a "restart required" note, since the language is fixed at start-up.

**Right-to-left work, only for ar, he or fa** ([WPF bidi docs](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/bidirectional-features-in-wpf-overview))
- Set `FlowDirection` per window.
- Keep the ArcGauge and battery/arrow icons left-to-right; Path shapes inherit mirroring.
- Keep host names, IP:port and SHA-256 values in `{0}` left-to-right inside sentences.
- Decide between Arabic and Western digits.

### Translation platform

**Recommendation: Hosted Weblate, Libre plan.** It is libre software, which fits a GPL project.

| | Hosted Weblate (Libre) | Crowdin (open source) |
|---|---|---|
| Eligibility | Public projects, 160k-string cap ([plan page](https://weblate.org/en/hosting/)). A 2020 post adds an OSI- or FSF-approved license requirement ([post](https://weblate.org/news/archive/weblate-even-more-open-now/)). Current terms not confirmed: hosted.weblate.org returned 403. | Must be project lead, 3+ months of activity, no commercial tie-ins ([terms](https://crowdin.com/page/open-source-project-setup-request)) |
| Translations | Stay yours | Added to Crowdin's shared translation memory |
| Role | First choice | Fallback |

**How Weblate would plug in**
- One component: file mask `src/WinNutNg.App/Translations/strings.*.json`, base file `strings.en.json`, format "JSON file".
- Weblate pulls on a GitHub webhook and pushes via a push URL or pull requests ([continuous localization](https://docs.weblate.org/en/latest/admin/continuous.html)).
- CI on Weblate's PRs runs `TranslationTests`, which catches missing keys and placeholder mismatches.
- Simple JSON can't carry in-file comments ([Weblate JSON docs](https://docs.weblate.org/en/latest/formats/json.html)).
- `Loc.AvailableLanguages` still needs updating by hand, or generating from the files.
- Upstream must leave the deprecated Multilingual App Toolkit anyway (#226, #58), and Coco.Nut has the same 7 languages, so a shared Weblate project could serve WinNUT, Coco.Nut and WinNUT-ng.

**Open decisions** (PLAN.md): whether to set up Hosted Weblate, who reviews each language, whether to answer #246 now.

## Problems found in WinNUT-ng's own code

The research turned up these problems in WinNUT-ng; each was then confirmed in the code. All are fixed, with tests. Detail is in [PLAN.md](PLAN.md#known-problems-in-winnut-ng).

| # | Problem | Found via | Release |
|---|---|---|---|
| — | A pinned certificate was skipped for any CA-valid certificate (`NutClient.cs:219–222`), contradicting the README. | Coco.Nut comparison | a3 (`32ab770`) |
| 1 | FSD acted on while online, and a pending FSD shutdown never cancelled (upstream #55) | Issue survey | a3 |
| 2 | Charge and runtime estimated from battery voltage could trigger a shutdown | Main review | a3 |
| 3 | A limit of 0 didn't mean "off" (#195) | Main review | a3 |
| 4 | The "login failed" warning was wiped by the first good poll (`UpsMonitor.cs:161`) | Coco.Nut comparison | a3 |
| 5 | An exception in a `SnapshotReceived` handler forced a reconnect | Coco.Nut comparison | a3 |
| 6 | 2.2 registry settings weren't imported | PR survey (#114, #140) | a3 |
| 7 | Unbounded line and list reads | Coco.Nut comparison | a4 |
| 8 | `Dispose` could dispose the command lock mid-command | Coco.Nut comparison | a4 |
| 9 | Discover had no credentialed retry for the UniFi `LIST UPS` (#239) | Issue survey | a3 |
| 10 | Copy didn't catch a locked clipboard (#198) | Issue survey | a3 |
| 11 | "Start with Windows" path written only on save (#67) | Issue survey | a3 |
| 12 | The command timeout didn't cover the lock wait | Coco.Nut comparison | a4 |

Also noted, not tracked as a problem: malformed list lines are dropped silently.

## Not found or uncertain

- **Reddit:** not reachable (blocked for the search tool). User-voice evidence comes from GitHub and the Netgate, Unraid and Synoforum forums.
- **Not found:** "Kirill's .NET nutclient", any PowerShell NUT client, and a 2025 field report of upsmon or `nut.exe` failing a Windows shutdown.
- **Windows display-language share:** no usable data; Steam is a proxy.
- **Weblate Libre terms:** confirmed from https://hosted.weblate.org/hosting/ (2026-12-03): OSI/FSF licence, public source, translations in the same repository, Weblate named in the README, and "established" projects, with a reasonable number of contributions and at least three months of active development. A 14-day trial; projects not approved by then are removed. WinNUT-ng qualifies about March 2027.
- **LOGIN refusal for anonymous users:** expected from the protocol, not tested on a real upsd.
- **Open issue count:** 44 (full issue read) vs 46 (client survey).
- **NUT 2.8.5 date:** 2026-04-07 on networkupstools.org, 3 April on the GitHub release page. The GitHub release page's dates for 2.8.3 and 2.8.4 didn't match the site's news and are not used here.
- **Translation effort per language:** an estimate, not sourced.
