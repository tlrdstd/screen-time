# Agent instructions

This repository is public. Never commit personal or household information, including:

- real names of people or children
- email addresses
- Windows account names
- host names or domains, including local network and public domains
- IP addresses
- MQTT usernames
- passwords or tokens
- device names
- screenshots or logs from real computers

Use placeholders such as "Example Child", `broker.example.com`, and
`homeassistant.local`. Keep real settings in local files ignored by Git.
Before committing, check every new or changed file for this information.

## Maintenance

- After each phase, stop and run a complete complexity review of the entire
  app. Remove awkward workarounds, complex interactions and just-in-case
  checks. Aim for consistency, simplicity and maintainability. Complex handling
  of arcane Windows features needs strong justification that no simple
  alternative exists.
- Reviews are read-only first and propose pull-request-sized batches. Record
  the owner's decisions and don't revisit them without new evidence.
- Prefer the smallest clear solution. Use well-maintained libraries when they
  fit without substantial workarounds. Ask the owner before adding speculative
  error handling or workarounds.
- Tamper resistance is out of scope: treat the child as a normal user and add
  no anti-tamper safeguards.
- Locking a few seconds late is fine; don't optimize around or past that
  delay (owner decision).
- Remove one-time upgrade steps (such as migrating older installs) in the next
  cleanup pull request after every computer has updated past them.
- Verify each new test fails before the fix. Back claims with raw evidence such
  as test output, log lines or screenshots; keep real ones out of the
  repository (see above).
- Stop at the first app or deployment failure and report it instead of
  stacking workarounds.
- Keep on-screen text minimal. Keep documentation concise and current: describe
  the design as built and only the reasoning that still matters.

## Owner decisions

- Users get read and execute on the whole install folder; only `data` is
  protected. Updates download under the install folder.
- One PowerShell: scripts target the built-in Windows PowerShell 5.1.
- Home Assistant scripts are the only control path; no MQTT buttons or numbers
  for approve, deny, lock or grant.
- The lock screen runs as the child, like the tray. Closing it in Task Manager
  is acceptable; the service relaunches it.
- Lock-screen requests are cancelled when the screen unlocks.
- Lock now ends the day's screen time: it uses up the remaining regular time and
  discards extra time, so a later grant gives exactly the granted minutes.
- No per-child message on the "time's up" screen.
- No audio muting.
- Keep the administrator-token check and the service-launched tray.
- No "Sending…" text: a request shows "Waiting for approval" with the next status.
- The **Screen locked** sensor reports the lock the service enforces on the
  child's active session, not a signal from the lock screen.
- Helper pipe messages have no length cap (no anti-tamper safeguards).
- Daily limits come from seven Number helpers per child, one per weekday, not
  weekday and weekend helpers or data in the Schedule helper's blocks.
