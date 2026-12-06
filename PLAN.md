# WinNUT-ng plan

Where WinNUT-ng stands, what users of Windows NUT clients actually need, and what to build next. This plan comes from research done on 2026-12-01/02:

- All 126 issues, 69 pull requests, 51 discussions and 27 releases of [nutdotnet/WinNUT-Client](https://github.com/nutdotnet/WinNUT-Client).
- [Issue #40](https://github.com/nutdotnet/WinNUT-Client/issues/40), [nutdotnet/Coco.Nut](https://github.com/nutdotnet/Coco.Nut), and the [`preMain` branch of SebastianOehm/Coco.Nut](https://github.com/SebastianOehm/Coco.Nut/tree/preMain).
- A survey of other Windows NUT clients and of official NUT for Windows.

Every bug listed under [Known problems](#known-problems-in-winnut-ng) was confirmed in our code, not just reported by the research.

Issue numbers like #46 refer to nutdotnet/WinNUT-Client unless stated otherwise.

## Where things stand

- **Released:** [3.2.0](https://github.com/dmang-dev/winnut-ng/releases/tag/v3.2.0), with x64 and ARM64 MSIs and portable builds: 25 languages with right-to-left layout, and updates from inside the app. 3.1.0 went no further than its release candidates. In testing: [3.3.0-rc.1](https://github.com/dmang-dev/winnut-ng/releases/tag/v3.3.0-rc.1), with a first-run setup, LAN discovery, demo mode and settings import for deployment. CI builds, tests and drafts releases from tags.
- **Has:**
  - several UPSes
  - an async NUT client with reconnect
  - STARTTLS with certificate pinning
  - optional LOGIN
  - shutdown on charge, runtime, the LB flag or FSD, with a countdown, postpone and test mode
  - the Fluent UI, tray icon and toasts
  - a variables browser
  - 2.3+ settings import
  - 25 languages, with right-to-left layout
  - updates from inside the app, and automatic updates in service mode
- **In alpha.3:** a pinned certificate is enforced, and the whole [alpha.3 roadmap](#300-alpha3-make-shutdown-decisions-trustworthy) is done. **In alpha.4:** the remaining NUT client problems are fixed. **In beta.1:** Windows service mode. **In beta.2:** event actions and outage history. **In rc.1:** per-UPS limits, redundant power supplies, rated power and battery values, settings export and import. **In rc.2:** fixes to the countdown order, Cancel and sleep with redundant UPSes, stale data, and the service warning during upgrades. **In rc.3:** sleep and wake: the countdown pauses, a computer woken on battery is protected again, and wakes with nobody present are noticed. **In rc.4:** sleep or hibernate that isn't possible shuts down instead. **3.0.0** is rc.4 as a stable release. **3.2.0** adds 25 languages, right-to-left layout and updates from inside the app. See [CHANGELOG.md](CHANGELOG.md).
- **Decided:** releases stay unsigned. Azure Artifact Signing and SignPath were tried on other projects and weren't viable. The README covers SmartScreen and checking hashes instead.

## The landscape

### Upstream: nutdotnet/WinNUT-Client

**Activity**
- It has one active maintainer.
- The last stable release is v2.2.8719 (2023-11); 2.3 has had pre-releases only, the latest v2.3.9492 (2025-12).
- There are no code commits in 2026, though the maintainer still answers discussions.

**Direction**
- The maintainer [announced in #40 (2022)](https://github.com/nutdotnet/WinNUT-Client/issues/40) that a C# successor, Coco.Nut, would replace WinNUT. [nutdotnet/Coco.Nut](https://github.com/nutdotnet/Coco.Nut) still holds only a README from 2022.
- The NUT.Net library it was to build on, [nutdotnet/nutdotnet](https://github.com/nutdotnet/nutdotnet), was last pushed in 2022. It is synchronous and has no STARTTLS.
- The maintainer has asked for contributors more than once (#32, discussion #185).

**Work that never landed**
- Service mode (#46, open since 2021)
- An events and scripts system (#92)
- An editable power factor (PR #241, open)

### Other rewrites and clients

| Project | Stack | Notes |
|---|---|---|
| [SebastianOehm/Coco.Nut `preMain`](https://github.com/SebastianOehm/Coco.Nut/tree/preMain) | C# .NET 10, Avalonia, SQLite | "Proof of concept" successor, mostly AI-written, 3 months old. Has history charts, a rule engine with webhooks and commands, and 2.x import. Monitors one UPS only. Its NUT client has no STARTTLS, SET VAR or INSTCMD. |
| [AslanCore/UPS-Hub](https://github.com/AslanCore/UPS-Hub) | C# .NET 10, Avalonia | The closest competitor (Nov 2026). Several servers and UPSes, LAN discovery, a setup wizard, experimental direct USB, and WinNUT import. |
| [RikoDEV/WinNutCPlus](https://github.com/RikoDEV/WinNutCPlus) | C# .NET 8, Avalonia | WinNUT rewrite with 8 languages and ARM64 builds. |
| [WinNUT-Rust-Client](https://github.com/tatsuyakari1203/WinNUT-Rust-Client) | Tauri | History charts, INSTCMD (battery test, beeper). |
| [Electron_Easy_UPS_Client](https://github.com/MysteryDove/Electron_Easy_UPS_Client) | Electron | Manages local NUT processes and keeps history. 22 languages. |
| Service-only: [hartez/WinNUT-Service](https://github.com/hartez/WinNUT-Service), [KD5RYN/nutclient](https://github.com/KD5RYN/nutclient), [nut-ups-monitor](https://github.com/travistodd099/nut-ups-monitor), [NUTService](https://github.com/nslythe/NUTService) | C# | Five separate attempts at the same missing feature. KD5RYN's has a "time on battery" trigger and scripts. |

### Official NUT for Windows

[v2.8.5](https://github.com/networkupstools/nut/releases) runs `upsmon` as a Windows service, but it is for experts only:
- It has no installer.
- It has no GUI.
- Configuration means hand-edited `.conf` files.
- It has no suspend handling.
- The service can start before the network is up and trigger a shutdown ([nut#3286](https://github.com/networkupstools/nut/issues/3286)).

**Conclusion:** no maintained client offers a Windows service with a proper GUI. That is the clearest gap in the field. WinNUT-ng's other strengths are STARTTLS with pinning, several UPSes, the native Fluent UI and the ARM64 builds.

## What users need

These are the themes from the upstream issues, pull requests and discussions, roughly in order of demand. "Status" is WinNUT-ng today.

| Need | Evidence | Status |
|---|---|---|
| Reconnect reliably after sleep, a network drop or a server restart, without a stream of toasts | #162 (41 comments), #104, #27, #65, #223, #233; the largest cluster | **Covered:** async, retries without limit, suspend/resume handling, and a reconnect when wall-clock time jumps, since Windows doesn't always send Resume (#27, #162). |
| Run as a Windows service (works with nobody logged in) | #46 (oldest open request), #55, #63, #243, discussion #161 | **Gap** |
| Shut down after N minutes on battery | #92, #55, discussions #146, #158, #240 | **Covered** (alpha.3) |
| Run scripts or commands on events (an upssched equivalent) | #92 ("a frequent user request"), #68, discussion #236 | **Gap** |
| Never shut down because a value is missing or wrong | #195 / PR #217, #55, #136, #116 | **Covered** (alpha.3): missing or negative values never trigger, the UI shows "—", a limit of 0 is off, and estimated values count only if you opt in. |
| Correct watts: override nominal VA, watts or power factor per UPS | #41, #69 ("a popular issue"), #120, #150, PR #241 | **Partial:** the estimate chain prefers measured power. No manual override. |
| Redundant power supplies: shut down only when *both* UPSes are low | #90, CapSpock's client, Eneru | **Gap:** today any UPS powering the PC triggers a shutdown. |
| Outage history and CSV export | #245; competitors have charts | **Gap** |
| Clear help for common setup mistakes (Synology allow list, wrong UPS name) | #79–#83, #96, #73, #194, #239 | **Covered** (alpha.3): errors point at the fix, and Discover logs in first. A setup wizard could still help. |
| Move settings to another PC | #121, #224, gawindx#176 | **Gap:** settings.json can be copied, but its password only decrypts for the account that saved it. |
| A Cancel button in the countdown, and the primary's time left | #244 | **Mostly covered** (alpha.3): Cancel for the user's own limits. The primary's time left isn't shown. |
| Fail-safe when the NUT server disappears during an outage (like upsmon's `DEADTIME`) | Discussion #240 | **Covered** (alpha.3), off by default |
| Language choice and more languages | #118, #246 (Arabic offer) | **Partial:** 7 languages and a language setting. See [Translations](#translations). |
| Locale-safe parsing | #123, #128, #45, #3, #5 | **Covered:** invariant parsing, and the tray tooltip is cut to the shell limit. |
| Up-to-date install guides and WinGet | Discussion #213; guides still point to 2021 builds | **Gap** |

### Server and device quirks to handle

- **Synology DSM:**
  - It runs an old `upsd` with an allow list.
  - It can return ACCESS-DENIED to LOGOUT (#80, #82) and to `VER` after resume (#162).
  - The UPS name must be `ups` (#14).
- **UniFi UPS Tower:**
  - An anonymous `LIST UPS` returns no entries and no `END`. It only completes once you're logged in (#239).
  - NETVER replies `OK 1`.
  - After a reconnect, LOGIN can fail with "already logged in".
- **Asustor:** the UPS name is `asustor` (#73).
- **CyberPower usbhid-ups:** reports a wrong `output.voltage`, e.g. 137 V on a 120 V unit (#101, #184). This is fixed in newer NUT, but Synology doesn't update.
- **Missing variables:**
  - `blazer_usb` has no `battery.runtime` (#157).
  - Several Eatons and a Powercom have no `battery.voltage` (#136).
  - An APC BX2200MI reports 0 % load below about 5 % (#122).
- **Driver restart:** model and power information can vanish until the next reconnect (#117).
- **Stale FSD:** a stale FSD flag can survive a power return and shut the PC down on every boot (#55).

## Known problems in WinNUT-ng

All of these were confirmed by reading our code. Problems 1–6 and 9–11 were fixed in alpha.3; 7, 8 and 12 in alpha.4. All have tests.

| # | Problem | Where | Severity | Status |
|---|---|---|---|---|
| 1 | FSD is acted on even when the UPS is online, and a pending FSD shutdown is never cancelled. A stale FSD flag (#55) could shut the PC down every time it starts. | `ShutdownPolicy.Evaluate` / `ShouldCancel` | High | Fixed |
| 2 | Charge and runtime *estimated* from battery voltage can trigger a shutdown. A UPS with a strange voltage curve could shut the PC down early. | `ShutdownPolicy`, `UpsSnapshot` | Medium | Fixed |
| 3 | A limit of 0 doesn't mean "off". A UPS that reports runtime 0 while on battery triggers immediately (#195 wants 0 = disabled). | `ShutdownPolicy` | Medium | Fixed |
| 4 | The "login failed" warning is cleared by the first good poll, so the user never sees it. | `UpsMonitor.cs:161` | Medium | Fixed |
| 5 | An exception in a `SnapshotReceived` handler is treated as a connection failure and forces a reconnect. | `UpsMonitor.cs:182–191` | Medium | Fixed |
| 6 | Settings from 2.2 and older (stored in the registry) aren't imported. Only the 2.3+ `user.config` is. | `LegacySettingsImporter` | Medium | Fixed |
| 7 | Reads have no limit on line length or list size. A broken or hostile server could use unbounded memory. | `NutClient.ReadLineCoreAsync` | Low | Fixed |
| 8 | `Dispose` can dispose the command lock while a command is still running. | `NutClient.Dispose` | Low | Fixed |
| 9 | Discover has no retry with credentials, so the UniFi `LIST UPS` (#239) times out with a generic error. | `SettingsViewModel.Discover` | Low | Fixed |
| 10 | Copy in the Variables window doesn't catch a locked clipboard (`0x800401D0` under RDP, #198). | `VariablesWindow.OnCopy` | Low | Fixed |
| 11 | The "Start with Windows" entry is written only when settings are saved, so a moved exe leaves a stale path (#67). | `AppController.ApplySettingsAsync` | Low | Fixed |
| 12 | The command timeout doesn't cover waiting for the command lock. Coco.Nut's timeout does. | `NutClient.SendCoreAsync` | Low | Fixed |

## Roadmap

The short version, kept up to date as releases ship, is [ROADMAP.md](ROADMAP.md). The detail below is the original plan.

### 3.0.0-alpha.3: make shutdown decisions trustworthy

**Status:** released.

The point of this release is that the tool never shuts down when it shouldn't, and always does when it should.

1. Fix problems 1–5 and 9–11 above, each with tests:
   - Ignore an FSD flag that was already set while the UPS was online at connect. Honour "follow FSD" strictly.
   - Add a "trust estimated values" option, off by default.
   - Make a limit of 0 mean "off".
2. **Shut down after N minutes on battery.** This is a new trigger, and the only reliable one for UPSes that report no runtime (#157, #195).
3. **Fail-safe when the server is lost during an outage.** If the UPS was on battery and the server stays unreachable for N seconds, treat it as critical, like upsmon's `DEADTIME`. Make it optional and off by default.
4. **Errors that point at the fix:**
   - For ACCESS-DENIED, mention Synology's "Permitted DiskStation Devices" list.
   - For UNKNOWN-UPS, offer Discover.
   - For a missing `END`, suggest entering credentials.
5. A **Cancel** button in the countdown (#244), shown only for triggers that may be cancelled.
6. Import settings from the 2.2 registry (problem 6).
7. Notice a jump in wall-clock time and reconnect (#27, #162), and retry DATA-STALE briefly before marking data stale. Both ideas come from Coco.Nut.

### 3.0.0-beta.1: Windows service mode

This is the biggest gap in the field and the most requested feature.

- **Split:**
  - `WinNutNg.Service` runs as LocalSystem and handles monitoring, shutdown decisions and actions.
  - The WPF app becomes a client: it shows the UI, the countdown and postpone, and edits settings.
- **Settings:** machine-wide in `%ProgramData%\WinNUT-ng\settings.json`, with an ACL limiting it to Administrators and SYSTEM. The password is protected with DPAPI `LocalMachine` scope, since `CurrentUser` doesn't work for a service.
- **App–service connection:** a named pipe with an ACL. Changing settings needs elevation; postponing the countdown doesn't.
- **Start-up:** the service starts after the network is up (delayed auto-start plus a dependency on the network), so it can't fire too early, which is what [nut#3286](https://github.com/networkupstools/nut/issues/3286) describes. On the first connect it waits for valid data before deciding anything.
- **Installer:** the MSI offers "Install as a service". Without it, the current per-user tray mode stays.
- **Countdown with nobody logged in:** the service acts on its own. With users logged in, every session's tray app shows the countdown.

### 3.0.0-beta.2: actions and history

- **Event actions** (#92, #68, discussion #236):
  - Run a program or script, call a webhook, or send an email (SMTP) on events: online, on battery, low battery, FSD, connection lost or restored, shutdown starting.
  - Each action can have a delay, and can be cancelled if the condition clears.
  - Actions honour test mode.
  - A pre-shutdown command, like PowerChute's command file, runs before the shutdown.
- **Outage history** (#245): start and end time, duration, lowest charge and runtime, and whether a shutdown happened, with CSV export. A small history chart should follow later.

### 3.0.0: per-UPS power policy

- **Per-UPS limits:** charge, runtime and time on battery, instead of one global set.
- **Group logic:** shut down when *any* UPS in a group triggers, or only when *all* of them do (#90, redundant power supplies).
- **Per-UPS overrides:** nominal VA, nominal watts and power factor (#69, PR #241), plus battery voltage limits for charge estimates (#136).
- **Settings export and import:** without the password, or with a passphrase (#121, #224). Catch a failed DPAPI decrypt and ask for the password again.

### After 3.0.0

The releases after 3.0.0 (languages and right-to-left, updates from inside the app, setup, UPS control, history, MQTT and Prometheus, complex power policy) are planned in [ROADMAP.md](ROADMAP.md). The 3.1 language list there replaces the waves below.

## Distribution and reach

- **Package managers:** WinGet, Scoop and Chocolatey packages are in `packaging/`. The plan for each is in [ROADMAP.md, Distribution](ROADMAP.md#distribution).
- **Install guides:** not pursued. We won't ask the authors of the Synology and Unraid guides to mention WinNUT-ng.
- **README:** says that WinNUT-ng is an independent project (done).

## Relationship with upstream and Coco.Nut

**Recommendation:** stay a separate project (not a GitHub fork, since no code is shared), but share the protocol layer.

- **Make `WinNutNg.Nut` a NuGet package under a neutral name.** Done in 3.6 as `NutSharp` (`src/NutSharp`); not published yet.
  - It has no dependencies and no Windows-only code.
  - Its protocol coverage is the most complete of the three C# clients: STARTTLS with pinning, SET VAR, INSTCMD, LIST RW/CLIENT, and protection against line breaks in arguments.
  - Coco.Nut's PLAN.md designs its `INutClient` to be swapped for a library later.
  - Packaging it means committing to a stable API and semantic versioning.
- **Borrow from Coco.Nut** (also GPL-3.0-or-later, so code can flow both ways):
  - limits on line length
  - a timeout that covers the lock wait
  - isolating exceptions per event subscriber
  - detecting clock jumps
  - a fake client for testing the monitor
- **Report Coco.Nut's bugs to its author:**
  - Line breaks in arguments aren't rejected.
  - Numeric error codes map to real enum values.
  - LOGIN is always sent, and a LOGIN failure stops monitoring.
- **Your call:**
  - Whether to contact the WinNUT maintainer and Sebastian Oehm about sharing the library.
  - Whether to offer WinNUT-ng as the successor #40 describes.
  - The maintainer controls the dormant `NUTDotNetClient` NuGet ID, which has about 49k downloads.

## Translations

### What users speak

- **Current languages:** WinNUT-ng ships the same seven languages as upstream and Coco.Nut: en, de, fr, ru, uk, zh-CN, zh-TW. None of the 49 active forks adds another.
- **Requests or offers for new languages:** only three:
  - Arabic: a volunteer offered a translation in [#246](https://github.com/nutdotnet/WinNUT-Client/issues/246) (2026-11) and asked whether right-to-left layout is wanted.
  - Italian: [gawindx#92](https://github.com/gawindx/WinNUT-Client/issues/92), with a drafted translation.
  - Spanish: a contributed CSV that was never merged ([gawindx PR #115](https://github.com/gawindx/WinNUT-Client/pull/115)).
- **Users who posted in a non-English Windows language** (from stack traces and posts in upstream issues and discussions): mostly German, Chinese and French, then Russian, and one Czech user.
- **Proxies for the wider user base:**
  - Synology DSM ships 21 languages, among them es, pt-BR, it, pl, ja, ko, cs, nl, tr and hu, but not Arabic.
  - QNAP's FAQ that recommends WinNUT is translated into pt-BR, ja, pl, cs and hu.
  - The [Steam language survey](https://store.steampowered.com/hwsurvey/), used as a proxy for Windows display languages, puts Spanish, Brazilian Portuguese, Japanese and Polish next after the languages we already have.

### Fix first (needed before adding any language)

1. **Use neutral culture names.** The files are named `de-DE`, `fr-FR` and so on, so Windows set to de-AT, de-CH, fr-CA or zh-HK falls back to English. Rename them `de`, `fr`, `ru`, `uk`, `zh-Hans` and `zh-Hant`, and add new languages as neutral cultures too, except `pt-BR`. Existing `language` settings that hold old names need mapping.
2. **Set WPF's `Language` to the UI culture.** Today only `CurrentUICulture` is set (`App.ApplyLanguage`), so WPF picks fonts as if the text were en-US. Japanese and Korean need this to get the right glyphs, and zh-TW probably does already.
3. **Stop building sentences from translated parts.** `Event_Executing` and `Event_TestModeExecuted` insert a translated action name into a sentence. That breaks grammar in pl, cs and ar. Use one full sentence per action. Rephrase count strings so they avoid plurals ("Variables: {0}").
4. **Test longer text.** Run a pseudo-localization pass (+40 % length, accented characters) against the fixed widths:
   - the Settings list column (240 px)
   - the dashboard's left column (300 px)
   - the Variables window's DataGrid columns
   - the countdown window (520 px)
5. **Add translator context:** one comment per key (requested in #31). The JSON files can't hold comments, so use a side file or Weblate's own annotations.
6. **Native review of the existing six translations.** They were machine-drafted. Start with German, the most used, which users criticised in 2.x (gawindx#134).

### Next languages

| Wave | Languages | Why |
|---|---|---|
| 1 | **es, pt-BR, it, pl, ja** | **es** and **it** have earlier community translations, and their authors could be invited to review. **es**, **pt-BR** and **pl** are the largest Latin-script groups in the proxies above. **ja** is the largest CJK group we don't cover. All are cheap except **ja**, which needs fix 2. |
| 1+ | **ko** | Add if a reviewer turns up. Needs fix 2. |
| 2 | **ar** | There's a volunteer, but it needs right-to-left work first (below). Reply to #246 now and say so. |
| Later, on request | cs, tr, nl, hu, sv, th, vi, id | Low demand. Most are cheap. |
| Not planned | he, fa | No demand found, and they also need right-to-left. |

Each language is about 1,000 words (229 strings), roughly half a day to a day for a native translator or reviewer.

**Right-to-left work (for Arabic):**
- Set `FlowDirection` per window.
- Keep the gauges and icons left-to-right.
- Keep host names, addresses and certificate hashes left-to-right inside sentences.
- Decide whether to show Arabic or Western digits.

### Translation platform

Use **Hosted Weblate (Libre plan)**, which is free for public, libre-licensed projects.
- It reads the existing `strings.*.json` files directly, with `strings.en.json` as the source.
- It sends changes back as pull requests, which CI checks with `TranslationTests` (missing keys and placeholder mismatches).
- Crowdin's open-source plan is the fallback. Its terms are stricter, and translations are added to Crowdin's shared memory.
- New languages still need adding to `Loc.AvailableLanguages` by hand, or that list could be generated from the files.
- Upstream also has to leave the deprecated Multilingual App Toolkit (#226). A shared Weblate project could serve WinNUT, Coco.Nut and WinNUT-ng.

## Not planned

- **Code signing:** decided against (see above).
- **Linux or macOS:** WinNUT-ng is a Windows client. The protocol library stays cross-platform.
- **Hypervisor awareness (#76)**, choosing the NUT server by the VM's host, and **direct USB access without NUT** (UPS-Hub has it experimentally): out of scope for a NUT client. Saving or shutting down this computer's own Hyper-V guests before it shuts down is a different thing, planned for 3.10.0.
- **Replacing our protocol library with Coco.Nut's:** we would lose STARTTLS, SET VAR and INSTCMD.

## Open decisions

1. The service-mode design above: LocalSystem service, ProgramData settings, named-pipe app. Agreed and shipped in beta.1.
2. Whether 3.0.0-alpha.3 should also include the shutdown-after-time-on-battery trigger, or stay a fixes-only release.
3. The timing of the protocol library package (named NutSharp), and whether to contact upstream and Coco.Nut.
4. The fail-safe default: off (safer against false shutdowns) or on (safer against a dead server). Proposed: off.
5. Translations:
   - Whether to set up Hosted Weblate.
   - Who reviews each language.
   - Whether to answer #246 (Arabic) now.
6. The [beta.2 design](docs/design-beta.2.md): event stream in the engine, history storage, the email library, test-mode defaults for actions, and programs running as SYSTEM in service mode.
7. The [3.0.0 design](docs/design-3.0.0.md): per-UPS limits, any-or-all redundancy, rated power and battery values, settings export and import. Agreed on 2026-12-02 and shipped in rc.1.
