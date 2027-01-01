# screen-time

Screen time management for Windows 11, controlled through Home Assistant. One
computer maps to one standard Windows account. The service counts console time
only while that account is active and unlocked. It shows a separate "time's up"
desktop without signing out the child. Administrator sessions, other accounts,
and Remote Desktop sessions are outside enforcement.

The weekly schedule and daily limit come from Home Assistant. A valid copy of
the rules, today's usage, and overrides are saved on the computer so enforcement
can continue after restart or while the broker is offline. Until the computer
receives valid rules, it does not lock. Daily usage resets at local midnight.
For Home Assistant schedules that span midnight, use one block on each day.
When the clock moves forward for daylight saving time, a block entirely in the
skipped hour does not open; a block that continues past the jump opens at the
first reachable local time.
Extra time is an active-use allowance: it clears a manual lock, can be used
outside the schedule, and expires at midnight. **Lock now** clears any unused
extra time and lasts until the next configured schedule block starts or a new
grant arrives. The daily limit still applies at the next opening. Phone requests
expire after 60 minutes and cannot be sent while Home Assistant is unreachable.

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
   allow Windows to read its `screen-time/<deviceId>/{rules,lock,grant,decision,approve,deny,install}`
   topics and write its `{state,availability,request,update}` topics and its nine
   discovery configuration topics under `homeassistant/`. Home Assistant must
   have the complementary access.
2. In [Helpers](http://homeassistant.local:8123/config/helpers), create a **Schedule** with allowed
   weekly blocks and a **Number** helper for daily minutes (minimum `0`, maximum
   `1440`, step `1`). Set the computer and Home Assistant to the same time zone.
3. In [Automations](http://homeassistant.local:8123/config/automation/dashboard), create an
   automation using [sync-rules.yaml](home-assistant/sync-rules.yaml). Replace
   the helper entity identifiers and topic's `child-pc` with your own. This
   automation uses `schedule.get_schedule` and sends the entire week, not just
   today's on/off state. Run its actions to publish immediately, or wait for its
   next refresh. Keep the rules message retained; do not retain commands,
   requests, or decisions.
4. Put [approve-time.yaml](home-assistant/approve-time.yaml) in
   `config/blueprints/automation/screen-time/` on the Home Assistant host. Create
   one automation from it per computer. Set the request and decision topics
   `screen-time/<deviceId>/request` and `screen-time/<deviceId>/decision` and
   select the parent's phone by entering its Home Assistant Companion
   notification action, such as `notify.mobile_app_parent_phone`. Set the dashboard
   path to the child's view, for example `/screen-time/child-pc`, and select
   the discovered **Pending request** sensor. Tapping the
   notification opens that view; expand the notification to see **Approve**
   and **Deny**. Home Assistant clears the tagged notification when the request
   is resolved or expires. Update the Windows app before using this blueprint.
5. After Windows connects, find the nine discovered entities on its MQTT device
   page. Paste [dashboard.yaml](home-assistant/dashboard.yaml) into a manual card
   and substitute the actual entity identifiers. Leave the usage sensor and
   lock-state sensor included in the Home Assistant recorder. The grant number
   adds the entered minutes each time it is set; it is not a total.
   The dashboard shows **Approve request** and **Deny request** only while
   a request is pending.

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
3. In an elevated terminal, install PowerShell 7 and the Desktop Runtime
   matching the published build:

   ```powershell
   winget install --exact --id Microsoft.PowerShell
   winget install --exact --id Microsoft.DotNet.DesktopRuntime.10 --architecture x64
   ```

   Open a new elevated terminal in the staging folder and register the service
   with PowerShell 7:

   ```powershell
   pwsh -NoProfile -File .\install.ps1 -PublishDirectory .\win-x64 -ConfigurationFile .\screen-time.local.json
   ```

   Use `--architecture arm64` for an Arm build. If script execution is blocked,
   use your usual organization-approved way to run the trusted script.
4. The installer registers `ScreenTime` as an automatic LocalSystem service.
   `%ProgramFiles%\ScreenTime\app` holds replaceable binaries and `data` holds
   the protected configuration and cached state. To replace a test build
   manually, stop the service, replace the contents of `app` with the new
   publish output, and start the service. Installed builds can then update
   themselves from GitHub releases. Keep `data` in place. To update settings, stop the
   service before editing `data\config.json`.

### Manual acceptance

Use a test child, a separate administrator, and the virtual machine's Windows
console, not Remote Desktop. Start with a short daily limit and two displays
visible to Windows.

1. Use the test child until the limit is reached. Confirm the separate
   desktop covers both displays, shows the next appropriate unlock, and mutes
   playing audio without signing the child out.
2. Use `Ctrl+Alt+Delete`. Confirm the Windows secure screen is usable. Select
   Task Manager and verify the helper returns to "time's up" when Windows
   exposes the normal child desktop again.
3. Request 15, 30, or 60 minutes. Confirm the screen shows the requested
   duration and disables the buttons while waiting. Expand the phone
   notification and deny one request; confirm the child stays
   locked. Approve a new request and confirm the normal desktop and prior audio
   mute state return promptly (target: about one second after Windows receives
   the decision).
4. Confirm that **Lock now** locks immediately, a direct grant clears it, and
   usage and lock transitions appear in [History](http://homeassistant.local:8123/history).
   Check that Windows lock, sleep, and a switched-away child do not accrue time.
5. Disconnect the broker after rules have synchronized. Check that requests are
   unavailable but limits still apply. Sleep or restart across the next
   permitted opening and confirm automatic unlock with the cached rules.
6. While the child is locked, switch to the administrator and check the
   administrator sees the normal desktop, can use audio, and is not charged any
   time or shown the lock screen. Switch back and verify enforcement resumes.
   As a separate check, configure the test administrator as the mapped account
   and verify the service still does not enforce it.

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

Each computer checks the latest release at startup and every six hours. A newer
release appears on the computer's **Screen Time app** update entity; select
**Install**. Windows downloads it to the protected `%ProgramData%\ScreenTime\updates`
folder, verifies the SHA-256, keeps the current app as `app.previous`, installs
the new app, and restarts the service; `data` is kept. If the new version is
not running and reporting its version within 60 seconds, the updater restores
`app.previous` and does not offer that version again. Older versions are never
installed. To install automatically, add an automation that runs
`update.install` on the update entity when its state changes to `on`.
Validate an update and a rollback on the test virtual machine before using
this on real child accounts.
