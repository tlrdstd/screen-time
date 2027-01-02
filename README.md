# screen-time

Screen time management for Windows 11, controlled through Home Assistant. One
computer maps to one standard Windows account. The service counts console time
only while that account is active and unlocked. It shows a separate "time's up"
desktop without signing out the child. Administrator sessions, other accounts,
and Remote Desktop sessions are outside enforcement.

The weekly schedule and each weekday's minute limit come from Home Assistant
(1440 minutes means unlimited). A valid copy of
the rules, today's usage, and overrides are saved on the computer so enforcement
can continue after restart or while the broker is offline. Until the computer
receives valid rules, it does not lock. Daily usage resets at local midnight.
For Home Assistant schedules that span midnight, use one block on each day.
Extra time is an active-use allowance: it unlocks immediately, can be used
outside the schedule, and expires at midnight. **Lock now** ends the day's
screen time: it uses up the rest of the daily limit and clears any unused extra
time, so a later grant or approval gives exactly its minutes. Requests
expire after 60 minutes and cannot be sent while Home Assistant is unreachable.
A parent can approve the requested amount or a different amount, or deny it.

The computer also records how long each app was in the foreground during
counted time, by executable name only (for example `msedge`), and resets it at
midnight. Time with no known app (for example while the tray restarts) still
counts against the limit but isn't listed. Some built-in Windows apps, such as
Calculator, appear as `ApplicationFrameHost`.

While the child is signed in, a tray icon shows the time left and when the
allowed hours end. Clicking it opens a small panel where the child can request
15, 30 or 60 more minutes early, with an optional reason. At 10, 5 and 1
minutes before the screen locks (from the daily limit or the end of the allowed
hours, whichever comes first), a small popup near the tray offers the same
request buttons. Only one request can be pending; approval adds extra time.
Warnings that cross midnight use the new day's schedule and allowance.

The "time's up" screen shows a countdown to the next scheduled unlock and the
same request buttons and optional reason as the tray. Unlocking cancels a
pending request from the lock screen, but not one from the tray.

The tray and the "time's up" screen run as the child, not as SYSTEM, and the
service restarts either within about 5 seconds if it exits. The "time's up"
screen uses its own Windows desktop, which has no taskbar, Start menu, Alt+Tab
or Win+D, and no other windows to switch to; a plain full-screen window can't
block those without keyboard hooks. The child can still end it from Task
Manager; it returns within about 5 seconds.

## Build

Use the .NET 10 software development kit. On macOS or Windows, run:

```sh
dotnet run --project tests/ScreenTime.Core.Tests
dotnet publish src/ScreenTime.Windows -c Release -r win-x64 --self-contained false -o publish/win-x64
```

Use `win-arm64` instead of `win-x64` for an Arm computer. The publish output is
framework-dependent; it does not bundle a runtime.

## Set up Home Assistant

1. Set up the [Mosquitto broker app](https://github.com/home-assistant/addons/tree/master/mosquitto)
   and the [MQTT integration](http://homeassistant.local:8123/config/integrations). Use a
   dedicated broker credential for each computer. Prefer TLS with a certificate
   trusted by the Windows computer and a host name matching that certificate.
   Do not expose the broker to the internet or allow untrusted clients to
   publish rules, grants, locks, or decisions. If using broker access lists,
   allow Windows to read its `screen-time/<deviceId>/{rules,lock,grant,decision,install}`
   topics and write its `{state,availability,request,event,update,apps}` topics and its
   discovery configuration topics under `homeassistant/`. Home Assistant must
   have the complementary access.
2. In [Helpers](http://homeassistant.local:8123/config/helpers), create a **Schedule** with allowed
   weekly blocks and seven **Number** helpers for each weekday's minutes, named
   for example "Child PC Monday minutes" so their entity IDs are
   `input_number.child_pc_monday_minutes` through `..._sunday_minutes`
   (minimum `0`, maximum `1440`, step `1`, display mode input field). Set the
   computer and Home Assistant to the same time zone.
3. In [Automations](http://homeassistant.local:8123/config/automation/dashboard), create an
   automation using [sync-rules.yaml](home-assistant/sync-rules.yaml). Replace
   the helper entity identifiers and topic's `child-pc` with your own. This
   automation uses `schedule.get_schedule` and sends the entire week, not just
   today's on/off state. Run its actions to publish immediately, or wait for its
   next refresh. Update every computer before changing an existing rules
   automation to this version; older versions ignore the new rules and keep
   their saved copy. Keep the rules message retained; do not retain commands,
   requests, or decisions.
4. Install the shared [package](home-assistant/packages/screen_time.yaml).
   In `/config/configuration.yaml`, add (once):

   ```yaml
   homeassistant:
     packages: !include_dir_named packages
   ```

   Copy the package to `/config/packages/screen_time.yaml`. In its
   `screen_time_notify_parents` script, replace `notify.mobile_app_parent_phone`
   with one action per parent phone. If the dashboard below uses a different
   path than `/screen-time/family`, change `dashboard` in the request
   notification automation. Check the configuration under
   [Developer tools](http://homeassistant.local:8123/developer-tools/yaml) and
   restart Home Assistant. To upgrade, replace the file, keep those edits, and
   restart.
5. After Windows connects, its six discovered entities appear on its MQTT device
   page as `*.screen_time_<device>_*`, where `<device>` is the deviceId with `-`
   replaced by `_`. Create a dashboard with the URL
   `screen-time`, open its raw configuration editor, and paste
   [dashboard.yaml](home-assistant/dashboard.yaml); its **Daily limits** card
   edits each weekday's minutes. Keep the usage sensor,
   lock-state sensor and pending-request sensor in the Home Assistant recorder.

### Approvals and history

A request notifies every phone in `screen_time_notify_parents` with **Approve
<requested> min**, **Approve 30 min** (for 60-minute requests), and **Deny**;
expand the notification to see them. Tapping it opens the dashboard. The
dashboard shows the pending request's minutes, time, and optional reason with
approve and deny buttons, plus **+15**, **+30**, **+60**, and **Lock now**.
Whichever parent acts first wins; the notification then clears on every phone.

The package scripts `script.screen_time_approve` (optional `minutes`),
`script.screen_time_deny`, `script.screen_time_grant` and
`script.screen_time_lock` are the only way to control a computer. They take
the computer's `device`. Grants and locks record in the logbook who acted when
the script runs. Approve and deny send who acted to the computer, which accepts
only the first decision for a request and reports it in its
`screen-time/<deviceId>/event` messages, for example "Example Parent approved
30 min for Example Child (requested 60 min at 6:40 PM, 'Zoom call')". Requests,
and requests that expired or were closed by extra time, a lock or the schedule,
are recorded from the same messages. When upgrading, update every computer
before the package, or approvals are logged as "Someone". All entries are
attributed to the child's **Screen locked** sensor, so the dashboard's
**Activity** card, which shows only that sensor, lists these entries alongside
lock and unlock history. The dashboard also graphs time used over 7 days and
lists today's minutes per app from the **Apps today** sensor, whose state is
the most-used app and whose `apps` attribute maps each app to whole minutes.

Every Sunday at 8 PM, the **Screen time - weekly summary** automation sends the
phones in `screen_time_notify_parents` one line per child for the week since
Monday, for example "Example Child: 9 hours 20 minutes, about 1 hour 20 minutes
a day. 3 requests: 2 approved for 45 minutes, 1 denied, 0 expired." Time used
comes from the usage sensor's long-term statistics, which are hourly, so the
current hour is left out. Request counts come from the
`sensor.screen_time_weekly_requests` sensor, which counts the `event` messages
since Monday and keeps its counts across restarts; events sent while Home
Assistant is down are not counted. Run the automation's actions to send the
summary so far.

The recorder keeps history and logbook entries for 10 days by default. For
longer history, add for example:

```yaml
recorder:
  purge_keep_days: 90
```

### Adding another child

For each additional computer: give it a unique `deviceId` and its own broker
credential; create its **Schedule** and seven weekday **Number** helpers and a
copy of the rules automation with its helpers and topic; and copy the dashboard
section, replacing the child's name, deviceId and entity IDs. The package is
shared and needs no changes.

Optionally, to add each child in a few lines instead of copying the whole
section, install **Streamline Card** from the
[Marketplace](http://homeassistant.local:8123/marketplace) and paste
[dashboard-streamline.yaml](home-assistant/dashboard-streamline.yaml) instead.
It shows the same cards from one template; each child's section sets only its
name, deviceId, entity and helper names. The plain `dashboard.yaml` needs no
add-ons.

## Install on the Windows test virtual machine

1. Sign in as the test child and run `whoami`. Use that exact Windows account
   name (not the Microsoft account email) in the setup file. Keep a separate
   administrator account available for recovery.
2. Copy the publish output, `install.ps1`, and [examples/config.json](examples/config.json)
   to the test virtual machine. Make a local copy named `screen-time.local.json`,
   fill in the fields, and use `\\` to escape the account's backslash in JSON.
   Use a unique `deviceId` matching the Home Assistant topics. Do not commit the
   file with the password. Restrict access to the copy and remove it from the
   staging folder after installation.
3. In an elevated Windows PowerShell window in the staging folder, install the
   Desktop Runtime matching the published build and register the service:

   ```powershell
   winget install --exact --id Microsoft.DotNet.DesktopRuntime.10 --architecture x64
   powershell -NoProfile -File .\install.ps1 -PublishDirectory .\win-x64 -ConfigurationFile .\screen-time.local.json
   ```

   Use `--architecture arm64` for an Arm build. If script execution is blocked,
   use your usual organization-approved way to run the trusted script.
4. The installer registers `ScreenTime` as an automatic LocalSystem service.
   `%ProgramFiles%\ScreenTime\app` holds replaceable binaries and `data` holds
   the protected configuration and cached state. Standard users can read and
   run the app (the child's tray runs from it) but cannot open `data`. To
   replace a test build
   manually, stop the service, replace the contents of `app` with the new
   publish output, and start the service. Installed builds can then update
   themselves from GitHub releases. Keep `data` in place. To update settings, stop the
   service before editing `data\config.json`.

### Manual acceptance

Use a test child, a separate administrator, and the virtual machine's Windows
console, not Remote Desktop. Start with a short daily limit and two displays
visible to Windows.

1. Use the test child until the limit is reached. Confirm the separate
   desktop covers both displays, and shows the next appropriate unlock without
   signing the child out.
2. Use `Ctrl+Alt+Delete`. Confirm the Windows secure screen is usable. Select
   Task Manager and verify "time's up" returns when Windows shows the normal
   desktop. End the lock screen process in Task Manager and confirm it returns
   within about 5 seconds.
3. Request 15, 30, or 60 minutes. Confirm the screen shows the requested
   duration and disables the buttons while waiting. Expand the phone
   notification and deny one request; confirm the child stays
   locked. Approve a new request and confirm the normal desktop returns within
   a few seconds.
   Request 60 minutes, approve 30 from the phone or dashboard, and confirm
   30 minutes are granted, the notification clears on every phone, and the
   **Activity** logbook names the parent who approved.
4. Confirm that **Lock now** locks immediately, a direct grant of 20 minutes
   leaves exactly 20 minutes, and
   usage and lock transitions appear in [History](http://homeassistant.local:8123/history).
   Check that Windows lock, sleep, and a switched-away child do not accrue time.
5. Disconnect the broker after rules have synchronized. Check that requests are
   unavailable but limits still apply. Sleep or restart across the next
   permitted opening and confirm automatic unlock with the cached rules.
6. While the child is locked, switch to the administrator and check the
   administrator sees the normal desktop and is not charged any
   time or shown the lock screen. Switch back and verify enforcement resumes.
   As a separate check, configure the test administrator as the mapped account
   and verify the service still does not enforce it.
7. As the child with more than 10 minutes left, check the tray tooltip and
   panel. Request 60 minutes with a reason from the panel, confirm the
   notification shows the reason and the panel shows "Waiting for approval",
   approve 30, and confirm the remaining time grows by 30 minutes. Let the time
   run down and confirm the 10, 5 and 1 minute warnings appear without taking
   focus, hide after about 15 seconds, and can send a request. End the tray
   process in Task Manager and confirm it returns within a few seconds.

### Recovery

From an elevated administrator PowerShell window, run `Stop-Service ScreenTime`.
The helper should release the desktop. To keep it off across restarts, run
`Set-Service ScreenTime -StartupType Disabled`. If you cannot reach an
administrator desktop, boot into Windows Safe Mode and disable the service
there. Inspect the Windows Application event log for source `ScreenTime`.
Re-enable with `Set-Service ScreenTime -StartupType Automatic` followed by
`Start-Service ScreenTime`.

## Releases and automatic updates

To release, push a `vMAJOR.MINOR.PATCH` tag from `main` (for example
`git tag v1.0.0 && git push origin v1.0.0`). The Release workflow runs the
tests and attaches `screen-time-win-x64.zip` and its SHA-256 file to a GitHub
release.

Each computer checks the latest release at startup and every hour. A newer
release appears on the computer's **Screen Time app** update entity; select
**Install**. Windows checks for the latest release again, downloads it to
`%ProgramFiles%\ScreenTime\updates`, verifies the SHA-256, keeps the current app as `app.previous`, installs
the new app, and restarts the service; `data` is kept. If the new version is
not running and reporting its version within 60 seconds, the updater restores
`app.previous` and does not offer that version again. Older versions are never
installed. To install automatically, add an automation that runs
`update.install` on the update entity when its state changes to `on`.
