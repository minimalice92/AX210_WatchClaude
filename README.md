<img src="docs/logo-128.png" width="72" alt="AX210_WatchClaude logo">

# AX210_WatchClaude

**A tray app that keeps an Intel AX210 Wi-Fi card steady for online gaming on Windows 11.**
It watches the driver, works around its firmware crashes, keeps the card on the best band and access point, and gives game traffic priority.

[![Download](https://img.shields.io/github/v/release/minimalice92/AX210_WatchClaude?label=download&color=5B6CFF)](https://github.com/minimalice92/AX210_WatchClaude/releases/latest)
![Windows 10/11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4)
![.NET Framework 4.8](https://img.shields.io/badge/.NET%20Framework-4.8-512BD4)
[![MIT license](https://img.shields.io/badge/license-MIT-green)](LICENSE)

<img src="docs/status.png" width="880" alt="The status window: health banner, ping, loss, signal and link tiles, a 3-minute ping graph, connection/system/game cards and the event list">

---

## Why it exists

It started with one gaming PC with an Intel AX210. On a good day Overwatch sat at a steady 50–60 ms. On a bad day it swung between 80 and 150 ms, with rubber-banding and disconnects. Windows' event log showed why:

- **The card's firmware kept hanging.** There were 716 crashes in six months (`NMI_INTERRUPT_HOST`: the chip stops answering and the driver force-resets it). Each crash drops the connection for a second or two.
- **94% of those crashes happened on one busy 5 GHz channel (44).** Another 5 GHz channel on the same router had about 300 connections and no crashes at all.
- **The card hopped constantly.** It moved between 2.4, 5 and 6 GHz and onto a Wi-Fi extender that broadcast the same network name, and each hop meant a new path and new latency. On 6 GHz it also showed short silent stalls.

Windows and the Intel driver have no setting for "stay off that channel", "stay on the router, not the extender" or "don't wander off mid-match". AX210_WatchClaude adds them. It reads your own crash history to decide what to avoid, so it fits any PC with an AX210-family card, not just the one it was written on.

> The crash codes come from the open-source Linux driver (`iwlwifi`, `fw/img.c`), so the app can name the exact firmware error behind each crash.

## Features

### Stays on the right band, channel and access point

| | |
|---|---|
| **Band lock** | Keeps the card on one band (5 GHz by default) using Intel's own driver settings, so the router's band-steering can't bounce it around. Band order is configurable (for example 5 › 6 › 2.4 GHz). |
| **Fallback from evidence** | When the preferred band is unusable, it steps down to the band that has behaved best on your PC: no crash in the last week, then the latest Band test, then stalls per hour. Band test scores and stall rates cover the last 30 days and only count for the card and home network they were measured with. Router outages, and stalls measured on an avoided access point or while Ethernet is in use, are left out. Where there isn't enough data, your band order decides. A working fallback stays in use until your first choice is usable again, except 2.4 GHz, the last resort: once a better-ranked band works again, the app tries it. |
| **Crash-prone channels** | The setup assistant finds 5 GHz channels that crashed the driver repeatedly on *your* PC. If the router moves onto one, the app switches band and checks back every few hours. |
| **Automatic quarantine** | Any band/channel that crashes 2 times in 30 minutes, or 5 times in 24 hours, is avoided for 24–72 hours. |
| **Extender avoidance** | Detects access points that broadcast your network name but aren't your router (a different vendor prefix from the router's). Then it steers to the router's own radio with a targeted connect. |
| **Transactional changes** | Every band change is verified: right band, OK channel, router answering. If any check fails within 60 s, the previous setup is restored. |
| **Fast downloads on 6 GHz** *(optional)* | A big download with no game open temporarily uses 6 GHz's faster link, then returns. |

### Fixes and prevents drops

| | |
|---|---|
| **Live crash decoding** | Watches the Intel driver's event log as it happens. Each crash is decoded to its firmware error (`NMI_INTERRUPT_HOST`, `SYSASSERT`, …) and labelled with the band and channel it hit. |
| **Recovery ladder** | Pings the router every second and the internet every 2 s. If the link drops: reconnect at 8 s, full reconnect at 30 s, adapter restart at 60 s, roll back to the last setup that worked at 120 s. It tells a Wi-Fi problem apart from an ISP outage. |
| **Pause** | Monitor only: the app watches and logs, and Windows handles Wi-Fi. Automatic fixes and low-latency mode turn off, and changes made for a running game are undone. If the app's own interrupted restart left the card disabled, it can still turn the card back on. Saved settings such as the band lock stay. The app warns that crash protection is off. Afterwards, recovery starts again from its first step. |
| **Low-latency mode** | While connected, keeps Windows' background Wi-Fi scans off and "media streaming mode" on, so the card never goes off-channel to scan. |
| **Tuned adapter profile** | Lowest roaming aggressiveness, no packet coalescing, no MIMO/U-APSD power saving, CTS-to-self, max transmit power. Re-applied after driver updates. |
| **Power settings** | Wi-Fi power saving at maximum performance, PCIe link power management off, and "allow the computer to turn off this device" off. |
| **Driver scorecard and rollback** | Tracks crashes per connected hour for each driver version, and keeps a copy of the current driver. If an update turns out worse, it tells you and offers a one-click rollback. Drivers that Windows Update installed on its own are marked as such. |

### Knows your router and your link

| | |
|---|---|
| **Other devices' traffic** | Reads your router's own traffic counters over UPnP on your local network, and subtracts this PC's traffic measured at the same moments. When another device downloads or uploads heavily during a game, you get a notice saying so, instead of wondering whether your Wi-Fi is acting up. Session reports show how much other devices used. |
| **Router restarts and internet drops** | Notices when the router restarted or its internet connection went down, and labels those outages accordingly. Recovery steps don't restart your adapter for a problem on the router's side. If the card still hears the router but the router isn't passing traffic, the restart waits up to 3 minutes. |
| **Router report card** | The checkup grades what your router advertises in its beacons: Wi-Fi generation, channel width, how busy the channel is, security, roaming standards, BSS color and whether game traffic priority reaches it. It marks settings that ISP gateways often lock. |
| **Router channel moves** | Many routers pick their own channel. When yours moves, the app logs it. A move onto a crash-prone channel gets fixed right away; a move onto a crowded one gets a notice. |
| **Link health** | A strip above the ping graph shows how many of this PC's frames need retries. The link rate is explained in plain terms, for example "Wi-Fi 6 · 2 streams · 80 MHz · top modulation". After a minute of heavy retries, or a link stuck far below its top speed, the app moves to a clearly better access point of your network if there is one. |
| **Why Wi-Fi dropped** | Every disconnect and failed connection is classified from Windows' reason codes (the same on any Windows language): the driver, the router, a firmware crash, you or another program, or the app itself. Recovery skips the adapter restart when the router rejects the password. |
| **6 GHz re-test** | After a driver update and every couple of weeks, while you're away from the PC, it compares 6 GHz with your current band and moves to 6 GHz only if it's clearly better. A one-day trial follows, and it moves back by itself if 6 GHz starts stalling or crashing. Also in the tray menu: *Try 6 GHz*. |
| **Sleep and wake** | Records how long Wi-Fi takes to come back after each wake. If trouble keeps following wakes, optional changes wait a few minutes after waking. |
| **Network ports** | Watches for Windows running out of TCP or UDP ports, and names the program holding them. |

### Handles the unusual

| | |
|---|---|
| **Card stops responding** | When a firmware crash takes the card off the PC, the app works through the fixes in order: it restarts Windows' Wi-Fi service if that stopped, turns the card back on if Windows switched it off during the crash, then restarts or rescans the device. If nothing works it tells you to shut down fully (a restart doesn't power-cycle the card). A card you turned off yourself is left alone. |
| **USB adapter fallback** | If the card stays gone for 30 minutes and a USB Wi-Fi adapter is plugged in, the app looks after that one instead, and switches back as soon as the card returns. Saved settings stay with the card they came from, so one adapter's settings never land on another. |
| **Wi-Fi off, airplane mode, Ethernet** | Wi-Fi switched off is shown as such, never as a dropout. While a cable carries the internet traffic, the app only watches Wi-Fi. |
| **Radar channels (DFS)** | When the router has to leave a radar channel (5 GHz 52–144), the app says so, so you know why Wi-Fi dropped and which channels avoid it. |
| **Metered connections** | Tests that use a lot of data ask first, and the update check is skipped. |
| **Random hardware address** | Turns Windows' random hardware address off on your home networks, so the router keeps recognizing the PC. It's put back on uninstall. |
| **Laptops** | On battery, Wi-Fi power saving stays at each power plan's own setting, except while a game runs. Afterwards it's put back on the plan it was changed on, even if the app was closed during the game by a crash or power cut. |
| **More than one home** | Other networks (a second home, dorm or office) can be managed like the main one. |
| **Back up and restore** | Exports your settings and history to a file, to restore after a reinstall or on another PC. |
| **Update notice and weekly summary** | Checks GitHub once a week for a new version, and sends a short weekly summary of dropouts, crashes and game sessions. Both can be turned off. |

### Made for gaming

| | |
|---|---|
| **Finds your games** | Anything you play from Steam, Battle.net, Epic, Ubisoft, EA, GOG, Xbox, Riot or Roblox folders, including games installed later, plus about 40 popular online games by name. A program only counts once it has been in the foreground, so background tools never do. |
| **Game traffic priority** | Tags each game's real-time (UDP) traffic as voice priority (DSCP 46 / WMM voice), so it goes first on the Wi-Fi uplink. Downloads are never prioritized. It's a Windows network policy that never touches the game, so it's anti-cheat safe. |
| **Waits for your game** | Non-urgent changes wait until the game closes. Urgent fixes, like an active driver crash, still happen. |
| **Wi-Fi Direct paused** | Pauses the Wi-Fi Direct virtual adapters during games, so the card doesn't leave your channel looking for casting or hotspot devices. Afterwards it turns them back on and checks they really are: Windows can bring the second one back a minute or two later, still off, so the app keeps trying until it's on. |
| **Pre-game check and session reports** | 15 s into each game it checks quietly and only speaks up if something is wrong. When the game closes you get a one-line report: ping, loss, stalls, crashes and where you were connected. |
| **Download warnings** | Tells you, by program name, when something on the PC downloads or uploads heavily during a game. |
| **Upload limiter** *(optional)* | Caps non-game uploads just below your line speed so big uploads don't add lag. |
| **Game streaming** | Steam Link, Moonlight, Virtual Desktop, GeForce NOW and similar count as game sessions once they're streaming. |
| **Mesh networks** | During a game, keeps the PC on the mesh node it started on, so Windows can't hop it to another node mid-match. |
| **Bluetooth headsets** | Bluetooth shares the card's antenna. The pre-game check warns when a Bluetooth device is connected while Wi-Fi is on 2.4 GHz, and the checkup shows whether your sessions stall more with Bluetooth on. |

### Tests and diagnostics

<img src="docs/checkup.png" width="880" alt="Network checkup results: about 25 checks graded OK, WARN or FAIL">

| | |
|---|---|
| **While a test runs** | The status banner says which test is running, its current step and about how long is left. |
| **Network checkup** | About 25 checks graded OK, WARN or FAIL: link, signal, router and internet ping, IPv6, MTU, extenders, the router report card (width, channel load, neighbours, security, roaming), UPnP and NAT type, MAC randomization, power settings, TCP, Wi-Fi Direct, low-latency mode, adapter profile, game priority, driver, DNS, UDP ports, and more. |
| **Latency test** | 30 s at 4 pings/s to the router, 1.1.1.1 and 8.8.8.8, with percentiles and stalls. |
| **Speed test** | Download and upload speed, plus latency under load (a bufferbloat grade). |
| **Band test** | About a minute on each band, scored on pings, loss and stalls, with each band's share of resent frames shown alongside. The scores help choose the fallback band. Your band order doesn't change: if another band wins, the result says how to switch to it. |
| **Stability test** | 10 minutes of pings plus download bursts, counting crashes, loss and stalls. |
| **Driver latency test** | For 30 s, it times every driver call (DPCs and interrupts) with a short Windows trace, pings the router at the same time, and names the drivers behind the longest calls. It shows whether a slow ping came with a long driver call. Needs administrator rights, changes no settings, and deletes its trace. The checkup also shows how busy drivers keep the processor around stalls. |
| **DNS benchmark** | Cloudflare, Google, Quad9, OpenDNS and AdGuard over IPv4 and IPv6. It switches only for a clear win (at least 2 ms and 10% faster). |
| **History** | Per-channel table (hours, crashes, stalls), game list, game sessions, driver versions, and a full event timeline. |
| **UDP port watch** | Warns before Windows runs out of UDP ports (Tcpip 4266) and names the app using them. |

<img src="docs/channels.png" width="880" alt="Channels tab: hours, live and historical crashes, associations and stalls for every band/channel">

### Set up for you

<img src="docs/setup.png" width="430" alt="Setup assistant: detected adapter, network, extenders and crash-prone channels">
<img src="docs/settings.png" width="430" alt="Settings window">

- **Automatic setup.** On first run it detects your adapter, driver and what it supports (band locking, 6 GHz), your home network, extenders, and crash-prone channels from your own event log, and applies the settings by itself. It only auto-avoids what it's sure of: an extender has to be told apart from the router by the gateway's MAC address, and a channel has to have crashed the driver repeatedly. A notification says what it set.
- **Setup assistant.** The same detection, with every finding (including possible extenders it wasn't sure about) and your NAT/UPnP status, to review and change. Open it from Settings or the tray menu any time.
- **Settings window.** Every option has plain-English help, toggles, validation and live apply, plus a button to open the raw `config.json`.
- **Follows Windows light/dark mode.** The app, tray menu and installer all switch with it.

## Install

1. Download **`AX210_WatchClaude-Setup-x.y.z.exe`** from [Releases](https://github.com/minimalice92/AX210_WatchClaude/releases/latest).
2. Run it and click **Yes** on the Windows prompt, then **Install**. *Desktop shortcut*, *Start menu* and *Start with Windows* are pre-checked.
3. Click **Finish**. The app opens and sets itself up for your PC, then shows a notification with what it chose.

After that it lives in the tray (the Wi-Fi icon by the clock). The icon turns amber for a warning and red for a problem. Left-click for the status window; right-click for tests and options.

> **Why does it need admin rights?** Changing adapter settings, power settings and traffic priority needs them. The installer creates a scheduled task that starts the app with those rights when you sign in, so you never see a UAC prompt after installing. The task also restarts the app within 5 minutes if it ever stops. *Exit* in the tray menu means "off until next sign-in".

**Uninstall** from *Settings → Apps*, like any other app. It asks whether to put your adapter, DNS and power settings back the way they were (on by default) and whether to delete its logs and settings (off by default). The rules it added (game priority, upload limiter) are always removed, and Wi-Fi Direct is turned back on. Right after a game, that can take up to 3 minutes, while it waits for Windows to bring the second Wi-Fi Direct adapter back.

### Compatibility

| | |
|---|---|
| **Best on** | Intel AX210 / AX211 / AX411 (Wi-Fi 6E) on Windows 11 with Intel's driver |
| **Also works on** | Other Intel Wi-Fi 6/6E/7 cards (AX200, AX201, BE200…). Features adapt: no 6 GHz means 5 and 2.4 GHz only. |
| **Other brands** | Monitoring, low-latency mode, game priority, tests and the checkup work. Band locking is Intel-only, so it stays off. |
| **Standard (non-admin) accounts** | Runs in monitor-only mode: it watches, tests and reports, but can't change adapter settings. |
| **Needs** | Windows 10 1809+ or Windows 11, .NET Framework 4.8 (built into both) |

## How it works

<details>
<summary><b>Reading the crash codes</b></summary>

Every firmware crash writes events 5002/5005 from the `Netwtw14` provider to the System log. The event's binary data is an `IO_ERROR_LOG_PACKET`. After its 40-byte header, word 0 is the firmware error ID, for example `0x20000066`. With the top nibble masked off that is `0x66`, which Intel's Linux driver names `NMI_INTERRUPT_HOST`: the firmware stopped responding and the driver forced a reset. Word 4 is the code address where the firmware was stuck.

Event 7021 is logged at every association. It carries the BSSID (8 bytes before the SSID) and the channel (84 bytes after it). Matching each crash to the association before it gives a crash count per band and channel, going back about 180 days. That is what the setup assistant and the Channels tab show.
</details>

<details>
<summary><b>Band locking and steering</b></summary>

Band control uses the Intel driver's own advanced properties:

- `WirelessMode`: 17 = 5 GHz only, 32 = 2.4 GHz only, 34 = dual band
- `Is6GhzBandSupported`
- `RoamingPreferredBandType`: 2 = prefer 5 GHz, 3 = prefer 6 GHz

The Intel driver only uses 6 GHz in a dual-band Wireless Mode. In 5-only or 2.4-only mode it hears no 6 GHz network at all, even with the 6 GHz band turned on. So the 6 GHz profile is dual band with 6 GHz preferred: it can't lock 5 GHz out the way the 5 GHz profile locks out 6 GHz. If the card settles on another band, the app steers it back to the router's 6 GHz radio, backing off when 6 GHz is too weak to keep.

They are applied with `Set-NetAdapterAdvancedProperty`, and the app verifies the result before keeping it. To steer between access points it calls `WlanConnect` from the Native Wi-Fi API with a desired-BSSID list, so it can pick the router's own radio over an extender that uses the same network name. Low-latency mode uses `WlanSetInterface` (background scan off, streaming mode on). Windows resets both whenever no app holds them.
</details>

<details>
<summary><b>Game traffic priority</b></summary>

For each game it adds a Windows QoS policy: `New-NetQosPolicy -AppPathNameMatchCondition <game.exe> -IPProtocolMatchCondition UDP -DSCPAction 46`. The Wi-Fi driver maps DSCP 46 to the WMM *voice* queue. Only the game's UDP packets are tagged (that is its real-time traffic), never TCP downloads. The policies are named `AX210_WatchClaude_<game>` and are removed on uninstall.
</details>

## Files

| | |
|---|---|
| `C:\Program Files\AX210_WatchClaude\` | the app |
| `C:\ProgramData\AX210_WatchClaude\config.json` | settings (also editable in the Settings window). If a hand edit breaks it, the app runs on defaults without overwriting it, and tells you. |
| `…\state.json` | learned data: your original settings (for restore), quarantines, per-channel stats, games |
| `…\status.json` | live snapshot, updated every 5 s |
| `…\logs\watch.log` | timeline of everything it saw and did |
| `…\logs\benchmarks.log`, `logs\sessions.csv` | test results; one line per game session |
| `…\samples\YYYY-MM-DD.csv` | a 5-second record of band, channel, signal, ping and loss (kept 14 days) |
| `…\driver-backup\<version>\` | saved driver packages for rollback |

Only administrators can change the data folder. The settings drive an elevated app, so standard users get read-only access.

## Privacy

Everything stays on your PC. There's no telemetry, no account and no cloud service. The only network traffic is what the tests themselves need (pings, DNS queries, the speed test against Cloudflare's speed endpoints, and a UPnP query to your own router), plus a weekly check of this project's latest GitHub release, which you can turn off in Settings. The update check sends nothing about you or your PC. Reading your router's traffic counters and status uses UPnP on your local network only; you can turn it off in Settings (*Watch the router*).

## Build from source

You need Visual Studio 2019+ or the Build Tools (for the Roslyn C# compiler and .NET Framework 4.8), plus [Inno Setup 6.4+](https://jrsoftware.org/isinfo.php) for the installer (`winget install JRSoftware.InnoSetup`).

```powershell
.\build.ps1            # icon + installer art, the app, and dist\AX210_WatchClaude-Setup-<version>.exe
.\build.ps1 -AppOnly   # just build\AX210_WatchClaude.exe
.\tests\run.ps1       # the unit tests (without administrator rights; they change nothing on the PC)
```

| Source | |
|---|---|
| `src\AX210_WatchClaude.cs` | watchdog core: Wi-Fi API, adapter control, ping monitor, crash decoder, games, DNS, tests, tray |
| `src\Features.cs` | game sessions, Wi-Fi Direct, driver scorecard/rollback, upload limiter, network checkup |
| `src\Robust.cs` | card recovery and USB fallback, Ethernet, metered, DFS, mesh, Bluetooth, streaming, laptops, hardware address, updates, backup |
| `src\Router.cs` | the router over UPnP (traffic, restarts), report card, channel moves, link health, the 6 GHz re-test |
| `src\Beacon.cs` | what access points advertise in their beacons, and what a link rate means |
| `src\Reasons.cs` | why Wi-Fi disconnected, sleep and wake, network ports |
| `src\Dpc.cs` | driver CPU time (DPCs and interrupts) |
| `src\DriverLatency.cs` | the driver latency test: its kernel trace, driver names and report |
| `tests\` | unit tests (`tests\run.ps1`): compiled with the app's own sources, with stand-ins for anything that would change the PC |
| `src\UI.cs`, `src\Settings.cs`, `src\Setup.cs` | status window, settings, setup assistant, installer hooks |
| `src\Brand.cs`, `tools\MakeAssets.cs` | the icon and installer artwork, drawn in code |
| `installer\AX210_WatchClaude.iss` | Inno Setup script |

Handy switches: `--selftest <file> [--checkup]` writes a read-only diagnostic report, and `--render <png> [view] [--redact]` renders a window to an image (this is how the screenshots above were made, with network names and MAC addresses masked).

## Credits

Written by Claude (Anthropic) with [minimalice92](https://github.com/minimalice92), from one gaming PC's event logs. Firmware error names come from the Linux `iwlwifi` driver.

Not affiliated with Intel. Use at your own risk. Its changes (adapter, DNS, power and traffic-priority settings) can be reverted from the tray menu (*Restore original Wi-Fi settings*) or the uninstaller.

MIT licensed, see [LICENSE](LICENSE).
