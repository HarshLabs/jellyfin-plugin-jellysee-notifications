# Changelog

## 1.1.2.0

- Send alerts again on Jellyfin 10.11.9 and later. Jellyfin renamed the call
  that lists users, so the previous version loaded there, sent nothing and
  still reported healthy. One build now works on both sides of that change.
- Load on Jellyfin 10.11.0 to 10.11.7. The previous version was built against
  10.11.8, so older servers installed it and then marked it NotSupported.
- Report healthy only while alerts can really be sent. Failing user or access
  lookups, a rejected setup password, lost relay contact and overdue additions
  now show, so the app's own alerts can take over and administrators are
  warned. A deliberate wait, one damaged title or one missed contact does not
  count as an outage, and neither does a long first indexing that progresses.
- Keep sending during large imports. Finished lookups can no longer block the
  user list that is needed to send them.
- Keep the administrators' warning working while Jellyfin itself hangs.
- Look up the users once for a group of titles instead of once per title.
- Check every build against Jellyfin 10.11.0, 10.11.6, 10.11.8, 10.11.9,
  10.11.11, 12.0 and 12.4, and run all tests on both builds.
- Jellyfin 10.11 uses 1.1.2.0; Jellyfin 12 uses 1.1.2.1.

## 1.1.1.0

- Never let an older copy of the plugin take over again. On Windows, Jellyfin
  could not fully delete the previous version during an update restart, because
  its DLL stayed locked; only the DLL was left. On a later restart Jellyfin
  gave that leftover a generated plugin id that sorted ahead of the real one,
  deleted the new version as if it were older, and loaded the old one, which
  then sent a false "titles were removed" alert. The plugin now repairs every
  leftover older copy at each start: it marks the copy Disabled under the real
  id, so the newer version always wins, then removes it, or leaves it for
  Jellyfin to delete on the next restart if it is still locked. No admin
  action is needed.
- One-time cleanup only if a leftover already exists before updating (a
  `JellySee Notifications_<older version>` folder in the plugins directory
  holding only a DLL): stop Jellyfin, delete that folder, then update.
- Refuse to open notification state when a newer release has completed its
  migration into a later schema, so a revived older copy never compares
  outdated state. Every future schema keeps this check.
- Jellyfin 10.11 uses 1.1.1.0; Jellyfin 12 uses 1.1.1.1.

## 1.1.0.0

- Supervise every state failure, reopening only after the previous writer and
  cleanup have finished. Keep reporting `restartRequired` while ownership is
  uncertain, and reopen automatically when cleanup completes.
- Isolate census and live-item calls on two bounded threads with deadlines and
  a two-second processing budget. Keep ten-minute v3 heartbeats independent
  of library, sender and journal progress, with one monotonic attempt limiter.
- Capture coverage, immutable discovery time and live/recovery provenance.
  Fold recovery and expired additions into one entitled summary per outage;
  keep recovered removals and observed moves quiet.
- Re-probe repaired relays after non-retryable failures, and evaluate pending
  additions immediately on item updates.
- Send ready notices in fixed one-second batches instead of waiting for a
  minute of quiet. Keep relay backoff and the shared request limit, reserving
  ten calls per minute for binding reports.
- Add authenticated session-derived recipient bindings and minimal runtime
  health proof, plus elevated runtime diagnostics with a bounded, redacted ring.
  Runtime status is no longer written into saved configuration.
- Keep items Jellyfin announces again during a rescan quiet: an item already
  in the library, or removed and restored at the same path, no longer alerts.
- Migrate into versioned state while retaining original files for downgrade.
- Jellyfin 10.11 uses 1.1.0.0; Jellyfin 12 uses 1.1.0.1.
