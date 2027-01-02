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

While signed in, the child sees a live countdown and when allowed hours end in
the tray. A countdown popup appears at 15 and 2 minutes remaining on limited
days, without taking focus. It closes on dismissal or when a request is sent.
From either tray panel or the "time's up" screen, the child can request 15, 30 or 60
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
   weekly blocks, for example `schedule.child_pc`. Edit allowed hours there.
   Set the computer and Home Assistant to the same time zone.
3. Install the shared [package](home-assistant/packages/screen_time.yaml).
   In `/config/configuration.yaml`, add (once):

   ```yaml
   homeassistant:
     packages: !include_dir_named packages
   ```

   Copy the package to `/config/packages/screen_time.yaml`. In its
   `screen_time_notify_parents` script, replace `notify.mobile_app_parent_phone`
   with one action per parent phone. If the dashboard below uses a different
   path than `/screen-time/family`, change `dashboard` in the request
   notification automation.
4. Copy the [per-child package template](home-assistant/packages/screen_time_child.example.yaml)
   to `/config/packages/screen_time_<child>.yaml`. Replace all `child_pc` with the
   Schedule entity suffix (without `schedule.`), and `child-pc` with the Windows
   `deviceId`. These are two find-and-replace operations. The package creates
   seven daily minute fields (0–1440) and publishes retained rules when a helper
   changes, at startup and every five minutes. Check the configuration under
   [Developer tools](http://homeassistant.local:8123/developer-tools/yaml) and
   restart Home Assistant. The numbers start at 0 and restore their last
   values after a restart. Don't load the package alongside existing UI
   Number helpers or a rules automation for the same child.
5. Create a dashboard with URL `screen-time` and paste the
   [configuration below](#adding-another-child) into its raw configuration
   editor. Set all seven values in **Daily limits** before connecting Windows.
   After Windows connects, its entities appear on its MQTT device page as
   `*.screen_time_<device>_*`, where `<device>` is the `deviceId` with `-`
   replaced by `_`. Keep usage, **Screen locked** and pending-request sensors
   in the Recorder.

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

Give the next computer a unique `deviceId` and broker credential. Add one
**Schedule** helper and one copy of the per-child package as above, then add a
dashboard section. The shared package needs no changes.

Install **Streamline Card** from the
[Marketplace](http://homeassistant.local:8123/marketplace) and use
[dashboard-streamline.yaml](home-assistant/dashboard-streamline.yaml). For each
child, copy its section and set the display name, `deviceId`, entity suffix
(the `deviceId` with `-` replaced by `_`) and Schedule helper suffix.
Without Streamline Card, use the native [dashboard.yaml](home-assistant/dashboard.yaml)
and copy and edit its full child section instead.

## Set up a child's computer

1. Sign in to the child's standard Windows account and run `whoami`. Use that
   exact account name (not the Microsoft account email). Use a separate
   administrator account for installation and recovery.
2. As the administrator, download `screen-time-win-x64.zip` from the
   [latest release](https://github.com/tlrdstd/screen-time/releases/latest)
   and extract it to a private folder. Copy the included
   [examples/config.json](examples/config.json) to `screen-time.local.json`
   beside `install.ps1` and fill it in. Escape the account's backslash as `\\`
   and match the `deviceId` to Home Assistant. Never commit the filled-in file.
3. In that folder, run these commands in Windows PowerShell as administrator:

   ```powershell
   winget install --exact --id Microsoft.DotNet.DesktopRuntime.10 --architecture x64
   Unblock-File .\install.ps1
   powershell -NoProfile -ExecutionPolicy RemoteSigned -File .\install.ps1 -PublishDirectory .\win-x64 -ConfigurationFile .\screen-time.local.json
   ```

   For a manual Arm build, use `--architecture arm64`, point `-PublishDirectory`
   at its output, and use the repository's `install.ps1`.
4. Delete the staging copy of `screen-time.local.json`. Sign in as the child and
   confirm the tray shows time remaining once Home Assistant rules arrive.

### Manual acceptance

Use a test child, a separate administrator, and the virtual machine's Windows
console, not Remote Desktop. Start with a short daily limit and two displays.

1. Reach the limit. The "time's up" desktop covers both displays and shows the
   next local unlock time without signing the child out. After `Ctrl+Alt+Delete` and Task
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
6. With more than 10 minutes left, the tray tooltip and panel work. A request
   shows "Waiting for approval" and any reason on both child screens while
   pending. The countdown appears without taking focus at 15 minutes. Dismiss
   it or send a request and confirm it reappears at two minutes, even if the
   request is still pending. It does not appear automatically on unlimited days.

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

The installer registers `ScreenTime` as an automatic LocalSystem service. To
replace `%ProgramFiles%\ScreenTime\app`, stop the service, replace its contents,
then restart. Stop the service before editing the protected `data\config.json`.

Each computer checks the latest release at startup and every hour. A newer
release appears on the computer's **Screen Time app** update entity; select
**Install**. Windows downloads it to `%ProgramFiles%\ScreenTime\updates`,
verifies the SHA-256, keeps the current app as `app.previous`, installs the new
app, and restarts the service; `data` is kept. If the new version is not
running and reporting its version within 60 seconds, the updater restores
`app.previous` and does not offer that version again. To install
automatically, add an automation that runs `update.install` on the update
entity when its state changes to `on`.
