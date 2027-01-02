# screen-time

Screen time management for Windows 11, controlled through Home Assistant. One
computer maps to one standard Windows account. The service counts console time
only while that account is active and unlocked. It shows a separate "time's up"
desktop without signing out the child. Administrator sessions, other accounts,
and Remote Desktop sessions are outside enforcement.

The weekly schedule and each weekday's minute limit come from Home Assistant
(1440 minutes means unlimited, shown as **Unlimited** on the dashboard). The
computer saves the last valid rules, today's usage, and overrides, so
enforcement continues after a restart or while the broker is offline. Until it
receives valid rules, it does not lock. Daily usage resets at local midnight.
For Home Assistant schedules that span midnight, use one block on each day.

While signed in, the child sees the time left and when the allowed hours end in
the tray. From the tray panel, the warning popups 10, 5 and 1 minutes before
the screen locks, or the "time's up" screen, the child can request 15, 30 or 60
more minutes with an optional reason. Only one request can be pending; it
expires after 60 minutes and cannot be sent while the broker is unreachable.
Unlocking cancels a request sent from the lock screen. A parent can approve the
requested amount or a different amount, or deny it. Extra time unlocks
immediately, can be used outside the schedule, and expires at midnight.
**Lock now** ends the day's screen time: it uses up the rest of the daily limit
and clears unused extra time, so a later grant gives exactly its minutes.

The computer also records how long each app was in the foreground during
counted time, by executable name only. Some built-in Windows apps, such as
Calculator, appear as `ApplicationFrameHost`.

The tray and the "time's up" screen run as the child, and the service restarts
either within about 5 seconds if it exits. The "time's up" screen uses its own
Windows desktop, which has no taskbar, Start menu or other windows to switch to.

## Build

Use the .NET 10 software development kit. On macOS or Windows, run:

```sh
dotnet run --project tests/ScreenTime.Core.Tests
dotnet publish src/ScreenTime.Windows -c Release -r win-x64 --self-contained false -o publish/win-x64
```

The output is framework-dependent; it does not bundle a runtime. Releases
provide only x64 assets; for an Arm computer, build manually with `win-arm64`
instead of `win-x64`.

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
   the helper entity identifiers and topic's `child-pc` with your own. Run its
   actions to publish immediately, or wait for its next refresh. Keep the rules
   message retained; do not retain commands, requests, or decisions.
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
5. After Windows connects, its entities appear on its MQTT device page as
   `*.screen_time_<device>_*`, where `<device>` is the deviceId with `-`
   replaced by `_`. Create a dashboard with the URL `screen-time`, open its raw
   configuration editor, and paste [dashboard.yaml](home-assistant/dashboard.yaml).
   Keep the usage, **Screen locked** and pending-request sensors in the
   Recorder.

### Approvals and history

A request notifies every phone in `screen_time_notify_parents`; expand the
notification to approve the requested minutes, approve 30 (for 60-minute
requests), or deny. Tapping it opens the dashboard, which shows the pending
request with approve and deny buttons, plus **+15**, **+30**, **+60**,
**Lock now**, and a **Daily limits** card for each weekday's minutes. Whichever
parent acts first wins, and the notification clears on every phone. The
package scripts `script.screen_time_approve`, `script.screen_time_deny`,
`script.screen_time_grant` and `script.screen_time_lock` are the only way to
control a computer.

The dashboard's **Activity** card lists requests, their outcomes, who acted,
and lock history. The dashboard also graphs time used over 7 days, with a bar
for each day's total, and lists today's minutes per app.

Every Sunday at 8 PM, the **Screen time - weekly summary** automation sends the
phones one line per child for the week since Monday, for example "Example
Child: 9 hours 20 minutes, about 1 hour 20 minutes a day. 3 new requests. 2
approved for 45 minutes, 1 denied, 0 expired." Outcomes count decisions made
this week, including on earlier requests. Time used includes only hours that
the Recorder has compiled into long-term statistics, so the current hour is
left out; without any, the line says "Usage data unavailable." Events sent
while Home Assistant is down are not counted. Run the automation's actions to
send the summary so far.

The Recorder keeps history and logbook entries for 10 days by default. For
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

Alternatively, install **Streamline Card** from the
[Marketplace](http://homeassistant.local:8123/marketplace) and paste
[dashboard-streamline.yaml](home-assistant/dashboard-streamline.yaml), where
each child's section sets only its name, deviceId, entity and helper names.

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

   Use `--architecture arm64` for a manual Arm build. If script execution is
   blocked, use your usual organization-approved way to run the trusted script.
4. The installer registers `ScreenTime` as an automatic LocalSystem service.
   `%ProgramFiles%\ScreenTime\app` holds replaceable binaries and `data` holds
   the protected configuration and cached state. To replace a build manually,
   stop the service, replace the contents of `app`, and start the service. To
   update settings, stop the service before editing `data\config.json`.

### Manual acceptance

Use a test child, a separate administrator, and the virtual machine's Windows
console, not Remote Desktop. Start with a short daily limit and two displays.

1. Reach the limit. The "time's up" desktop covers both displays and shows the
   next unlock without signing the child out. After `Ctrl+Alt+Delete` and Task
   Manager, it returns over the normal desktop. Ending the lock screen or tray
   process in Task Manager brings it back within about 5 seconds.
2. From the lock screen, deny one request and the child stays locked; approve
   another and the desktop returns within a few seconds. Request 60 minutes,
   approve 30, and confirm 30 minutes are granted, the notification clears on
   every phone, and **Activity** names the parent.
3. **Lock now** locks immediately, a grant of 20 minutes leaves exactly 20, and
   usage and lock changes appear in [History](http://homeassistant.local:8123/history).
   Windows lock, sleep, and switching away from the child do not count time.
4. With the broker disconnected after rules synchronized, requests are
   unavailable but limits still apply, and a restart across the next allowed
   opening unlocks automatically.
5. The administrator sees the normal desktop while the child is locked, is not
   charged time, and is not enforced even when configured as the mapped
   account.
6. With more than 10 minutes left, the tray tooltip and panel work, a request
   with a reason shows the reason on the phone and "Waiting for approval" in
   the panel, and the 10, 5 and 1 minute warnings appear without taking focus,
   hide after about 15 seconds, and can send a request.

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
release. There is no Arm release asset.

Each computer checks the latest release at startup and every hour. A newer
release appears on the computer's **Screen Time app** update entity; select
**Install**. Windows downloads it to `%ProgramFiles%\ScreenTime\updates`,
verifies the SHA-256, keeps the current app as `app.previous`, installs the new
app, and restarts the service; `data` is kept. If the new version is not
running and reporting its version within 60 seconds, the updater restores
`app.previous` and does not offer that version again. To install
automatically, add an automation that runs `update.install` on the update
entity when its state changes to `on`.
