# JellySee Notifications

Jellyfin plugin release 1.2.0.0 for audience-scoped library notifications in JellySee.
Separate binaries support Jellyfin **10.11** (.NET 9, Controller/Model 10.11.0)
and **12** (.NET 10, Controller/Model 12.0.0). The 10.11 DLL/package version is
**1.2.0.0** and the 12 version is **1.2.0.1**, so upgrading the server
also offers a strictly newer compatible plugin. Jellyfin 10.10 is unsupported.
See [the changelog](CHANGELOG.md).

## Configuration

Install the matching ABI build, restart Jellyfin, and open Dashboard → Plugins →
JellySee Notifications. Enable notifications and paste the same relay secret used
by JellySee's Webhook integration. The password input never displays a saved
secret. Leave it blank to keep the saved value. The plugin trims surrounding
whitespace and rejects secrets longer than 4,096 characters. A failed save
leaves the previous settings active. If the settings file cannot be read,
the page disables Save and the configuration API rejects changes. Stop
Jellyfin, keep a copy of the damaged XML, restore a readable backup with
the correct permissions and restart Jellyfin. On Unix, saves create a
private file with at most owner read and write permissions.

The page shows the last successful contact for this setup since startup
and the last alert record accepted by the relay across setups. Acceptance
does not confirm delivery to a phone. Reopen the page to refresh it between
saves. Settings load/save exclusively through
Jellyfin's elevated plugin configuration API. The embedded page is static because
Jellyfin can serve configuration page resources without authentication.

The only allowlisted origin is compiled into the DLL:
`https://jellysee-relay.harshlabsllc.workers.dev`. The configuration's origin field
cannot redirect traffic elsewhere. HTTPS uses platform TLS validation, redirects
are disabled, and each full request (including its response-body read) has a ten-second deadline.
Authenticated endpoints are registered under `/JellySeeNotifications`:

- `POST /Bind`: `{"registration":"<32 lowercase hex>","profile":"profile-id"}`.
  The user comes only from the signed-in Jellyfin session. Approved tuples persist
  across restarts and are reported through the authenticated setup channel.
  Retention is 500 tuples per setup, with no per-user limit. At capacity, admission
  evicts the oldest tuple absent from the relay's authenticated current registration
  roster, then the oldest overall if every tuple is current. Cross-user replacement
  of an existing registration id is rejected. Bind returns success only after the
  relay accepts that tuple (ten-second report deadline); failure returns retryable 503.
- `GET /Health`: exactly `{"health":"healthy"|"not","setupId":"<64 hex>"}`,
  for any signed-in user. Apps cache proof for at most ten minutes and only
  suppress polling alerts for this same setup. Public relay status is informational.
- `GET /Diagnostics`: Jellyfin `RequiresElevation` policy, used by the config
  page for runtime status and the fixed-code, bounded diagnostics ring.

Capable apps register `CAP_SUMMARY = 4` and bind after every successful relay
registration, including weekly refresh and user/profile changes. Summary envelopes
use the contract's unchanged server/profile presentation key and open Recently Added.
Old apps receive no unsupported summary operation or recovery wake.

## Behaviour

Movie, Series, Episode, MusicVideo, Book and AudioBook additions wait for metadata
readiness, with a fifteen-minute fallback. An empty audience is retried for up to
thirty minutes. Disabled users are excluded. Addition audiences require both
`IsVisibleStandalone(user)` and a visible `CollectionFolder` returned by Jellyfin;
there is no additional interpretation of library allowlists or blocklists.
Removal audiences use current access to the indexed logical libraries.
Readiness checks share a user list within a processing slice. Before sending,
the worker checks Jellyfin visibility again for the batch. Jellyfin 10.11 and
12.0 require a fresh roster for each batch because some policy changes are
silent. On 12.1 and later the worker can reuse a roster for up to twenty
seconds. User updates and deletions invalidate it. Deleting a user also
removes their cached administrator access. Library changes and changes to an
item being checked invalidate the corresponding delivery decisions.
A verified empty audience is retried within a minute while the notice is
eligible. Failed checks wait for another turn so other titles can proceed.

One processing loop owns notification state. Callbacks enqueue bounded signals
with immutable receipt time and coverage. Census and live metadata calls run on
separate fixed workers with bounded queues. A third worker handles only the daily
metadata audit. A blocked audit does not prevent live work or membership checks.
ID queries have 120 seconds and other calls have fifteen seconds from the
start of execution. Queue time consumes neither budget. Pending calls yield
the processing slice, whose work budget is two seconds.
A separate heartbeat lane continues through blocked library, sender and state work.
The durable journal records transitions before changing the index. Checksums,
streaming reads, per-record limits, an atomic snapshot rename and a complete
snapshot footer handle crashes and corruption. Journal corruption truncates the
invalid tail after saving the damaged journal as `journal.ndjson.corrupt`.
Snapshot corruption moves the snapshot to `snapshot.bin.corrupt`.
Every transition and transaction checks aggregate state bounds, including bulk
rewrites; replay rejects the entire overflowing transaction or quarantines an
invalid snapshot. Portable managed .NET file operations create random temporary
files with `FileMode.CreateNew`, flush their contents with `Flush(true)`, then
replace target entries with `File.Move(..., overwrite: true)`. Existing files,
including quarantine destinations, are never opened for truncation. Existing
read/append paths reject symbolic links and reparse points; directory checks keep
state inside Jellyfin's plugin data path. Failed writes remove their temporary
files, and bounded startup recovery reclaims abandoned random temporary entries.
Transient adapter/database failures retain the loop, subscriptions and
scan progress, report `adapterUnavailable`, and retry with exponential delays
from one to sixty seconds. An isolated failed metadata update records a
diagnostic without leaving a persistent adapter failure. Shutdown cancellation
remains separate.
State I/O runs on a dedicated thread with a ten-second base deadline.
Replay and compaction get an additional second per 4 MiB of input.
Host startup yields before I/O. Every state failure is supervised: after proven
cleanup, reopen and replay with backoff from one second to five minutes. If an
operation or cleanup remains outstanding, report `restartRequired`, retain the
last-known counters, and reopen automatically only after clean completion. There
is never a second state writer. Shutdown does not join a blocked filesystem call.
Logs contain fixed codes, exception type and HResult only; diagnostics contain
UTC, monotonic time and fixed cause codes, with a 256 KiB cap and independent I/O.
Runtime health and counters are separate from saved configuration.

Versions 1.1 and 1.2 share the same state format and directory under `v6/`.
Only the released 1.0.1 root layout is imported, with notice
provenance classified as recovery. Legacy files stay untouched for downgrade;
re-upgrade resumes v6. Unreleased v4/v5 state is not imported.
Before downgrading to 1.1.2, let the ready queue drain. If two outages
overlap, 1.1.2 can leave the earlier summary waiting until it expires
because it only sends summaries for the recovery it still tracks.
See [storage details](docs/state-storage.md) for containment, atomic replacement,
recovery and residual filesystem limits.

The first comparison indexes existing titles silently. The plugin never
starts, queues or cancels a Jellyfin task. On first install or restart, it
can finish an import on that first comparison if **Scan All Libraries** is
idle, the last run has status **Completed**, and that run started after
all current folders were added. The plugin checks the last write time of
each folder’s `.mblink` shortcut in Jellyfin’s library settings. Renaming the
library moves those shortcuts with it. A finished 1.1.x index with unchanged
folders needs no new baseline.

If the scan history or a shortcut time is missing, the scan started too
early, or the last run was cancelled, failed or aborted, the plugin waits
for the next completed scan. A scan already running or starting during the
comparison takes precedence. Cancelling still counts as running. After the
scan completes, the plugin compares titles again before enabling alerts,
even for an empty library. A restart uses the history Jellyfin saved. A
crash during a scan can leave the previous result in place.

Only a scan that began after a library was added counts. Jellyfin 12.1 and
later can skip the scan of a library that is added while another scan runs.
Its import then finishes with the next one. If the clock of the storage that
holds Jellyfin’s settings runs ahead of the server’s clock, a new library can
also wait for the next full scan.

The page lists unfinished imports under “Libraries awaiting indexing”.
Wait for the next scheduled scan or run **Scan All Libraries** in Jellyfin
and reopen the page after comparison. Waiting for a scan to start does not
count as an outage. While it runs, advancing task progress counts toward
the coverage health check. Titles in a new folder stay silent during import.
Previously covered folders can resume live callbacks after comparison.

At startup and every fifteen minutes the plugin compares IDs using one unpaged
`GetItemIds` query per library over its physical roots. A first import with no
previous coverage pauses after comparison while it waits for a scan. If
Jellyfin has mapped only some configured folders, those folders can get
coverage. The others import silently when Jellyfin maps them. A library with
no physical roots remains uncovered. When a missing single root becomes
available, its old empty comparison cannot authorize live alerts. Finished
libraries take priority over first imports. A failed first import gets one
immediate retry before the remaining libraries. Persistent failures retry
at the next inventory. Each completed comparison renews coverage. The plugin
reads unknown IDs and verifies missing titles globally before removing or
rerouting them. Only logical CollectionFolder IDs appear in events.
Comparisons preserve the unvisited libraries when new requests arrive.

Metadata updates coalesce by ID separately from additions and removals.
Library folder changes request a comparison. On 10.11, removing a series or
season also requests one for its containing libraries because episode callbacks
can be missing. Playlist and collection edits request none. Baseline and repair
reads run in groups of up to 100, with changed index entries committed together.
An audit spread over each day refreshes folder and provider fingerprints for
updates missed by the callbacks. A failed audit read skips only that item.

Library inventory is checked every two minutes using `GetVirtualFolders()` plus
strict directory enumeration and shortcut counts. Two consecutive complete empty
polls are required before declaring every library gone. Unique directory renames
with equal location sets preserve continuity; unchanged libraries sharing paths
cannot conceal a deleted library. A library disappearance journals one
`rmlibrary` and removes its route from the index in the same transaction.

Coverage requires a complete, successful, durably committed pass in the current
subscribed worker session. Drops, failed/incomplete censuses, required-call
failures and restarts uncover libraries. Losing a queued addition uncovers its
libraries, or all libraries if its routes are still unknown. Outside initial
imports, callbacks received uncovered enter recovery. Ordinary
reconcile discoveries are live only with covered membership and a previous complete
pass no more than thirty minutes old. `FirstSeenAt` never changes during retries.
Recovery and expired additions produce one generic, currently entitled summary per
outage and bound profile, with no counts or titles. Empty/removals-only recovery is
silent. Summary entitlement is checked again on every submission and retry.
A failed lookup defers the summary. The worker waits for all expired
batches to join the recovery before sealing it. If the title proving access
disappears at handoff, the worker checks the remaining evidence again. A verified empty result can replace an
earlier positive result after a lost acknowledgement.

Title removals advance lifecycles, with twenty-four-hour tombstones and retained
lifecycle counters. One removal can match one addition with a different ID,
the same setup and type, and an equal nonempty provider fingerprint within
ten minutes in either order. Both become quiet. A deleted copy cannot
silence a later deletion as a replacement. A same-ID restore in the same
library cancels a pending removal throughout its hold. Removals normally
wait ten minutes. A scan can extend this to fifteen minutes per title.
A group spanning ten minutes then has five minutes left for checks and
delivery before its oldest member reaches thirty minutes. Matching additions
wait for the scan to end (up to thirty minutes), or for the ten-minute move
window when no scan is running. Unremoved copies/editions alert
normally, subject to the thirty-minute audible deadline. ItemUpdated re-evaluates
pending readiness immediately. A thirty-second check remains the backstop.
More than 200 matching removals within ten minutes stay together as a bulk
notice per library until the last hold ends. A unique library rename
also updates pending removal routes.

The first eligible event for a setup starts a one-second batching window.
Later events do not extend it. Each batch holds at most fifty events and
48 KiB of UTF-8 JSON. User hashes map to the request's users table through
an LSB-first bitmap. A missing user hash triggers a table refresh before
that event can leave. Only acknowledged IDs from the request retire outbox
entries. The response limit is 32 KiB
for binding reports and 16 KiB for events and heartbeats.

Event and binding requests share a limit of twenty per rolling minute.
Events can use at most ten. While events are waiting, binding reports can
also use at most ten. These limits and retry delays can postpone delivery.
Network errors, 429 and 5xx responses trigger backoff. Other HTTP failures
delay retries by fifteen minutes. Longer Retry-After delays take precedence.
Journal reopen preserves the rolling request windows and per-setup delays.
Successful binding reports reset the failure count for that setup.
Ordinary work expires twenty-four hours after queuing. A recovery that has
yet to issue a summary retains evidence for up to twenty-four hours from
the recovery start. An outstanding summary for a bound profile gets one
additional twenty-four-hour delivery window with its original event ID.
Acknowledged profiles stay retired. Setup retirement limits still apply.

Independent v3 heartbeats run every ten minutes with a twenty-minute lease.
A failed heartbeat retries after five minutes, subject to the rolling limit
and any longer Retry-After delay.
Heartbeats report progress, boot ID, assembly version, administrator hashes and
last-known counters. Heartbeat attempts are limited to twelve per rolling
hour across worker sessions. The first heartbeat waits up to thirty seconds
for storage. If administrator lookup fails, heartbeats carry the last verified
list for up to one hour from verification to cover the relay's warning delay.
Jellyfin user updates remove demoted or disabled administrators immediately,
but on 10.11.x and 12.0 policy changes raise no event and take effect in
the list at the next successful lookup.

Two consecutive credential rejections fail local health until an exchange
succeeds or the setup changes. Other relay failures require both two consecutive
failed exchanges and fifteen minutes since the last success (or the first
failure if none has succeeded).
A successful exchange on any route resets the streak for the current setup.
Queue ages and evaluation failures affect health only for the current setup.
Diagnostics retain the combined queue depth.

Ten minutes of failed roster lookups set `requiredCallStuck` and fail local
health. Item reads and audience checks have separate ten-minute timers.
Each requires failures on at least two distinct titles with outstanding
notices. Two failed removal checks count even in the same folder. Only a newer successful check of the same kind clears
those failures. Daily repairs do not reset the timers. An unevaluated or
failing addition also fails local health after twenty minutes while it
can still alert. This alone does not trigger an administrator warning. A deliberate
wait for a possible move or a verified empty audience does not count as a
failure. A verified empty audience still counts toward queue depth but
does not age the oldest ready alert.

A refresh of covered libraries does not count as lost coverage. During initial indexing,
new progress resets the thirty-minute coverage timer. Time spent with
notifications disabled does not carry over when they are enabled again.
Individual alerts expire thirty minutes after observation for every audience.

## Bounds and known losses

The callback channel holds 5,000 signals. Pending and outbox queues each hold
5,000 occurrences; overflow drops the oldest and increments the heartbeat's
counter. More than 2,000 users pauses audience evaluation and event sending.
The title index stops at 200,000 entries and permanently turns off addition
recovery by reconcile once full, while live callbacks still announce. Removing
an unindexed title relies on the app's checks. Tombstones are bounded at 200,000
and recent upgrade history at 5,000 entries.

Compact title records are **103 bytes**, plus a one-byte snapshot tag: the plan's
97-byte estimate did not include a persisted lifecycle counter, null flag or
folder count. A full index takes about 20.8 MB before other state. Audience hashes
are packed in the journal. Snapshots discard cached audiences and force a
fresh access check. Basic tombstones use 36 bytes plus a tag. Lifecycle counters use 20 bytes plus a tag and are capped at one million
unique removed IDs; exhausting that safety bound stops the worker rather than
resetting counters. Snapshot and journal reads
are bounded at 192 MiB each and 128 KiB per JSON record. The journal compacts at
4,096 transitions or before the next record could exceed 96 MiB.
If recovery evidence does not fit in the snapshot, compaction keeps the
excess in the v6 journal. Library metadata has a combined 28 MiB budget
to reserve room for alerts. Larger inventories remain incomplete.
The dashboard and heartbeat report actual state bytes.
In-memory dictionaries have .NET object overhead beyond the raw IDs.

The journal stores only a hash of the setup secret. Jellyfin's elevated
configuration supports the current setup plus up to nineteen retired setups.
Retired credentials remain eligible for up to twenty-four hours so pending
occurrences keep their original setup identity across a restart. Each setup has
its own retry schedule. Pending work keeps its original secret.
Retired credentials never appear in the page's input
or status, journal, outbox or relay HTTP bodies. Jellyfin's elevated settings
API returns the configuration to the dashboard. Disabling notifications,
clearing the current secret or uninstalling stops new requests for all setups.
Requests already in flight can finish. Jellyfin retains settings and state
on disk after uninstall, so reinstalling can resume the saved setup.
The relay can still issue its existing loss-of-contact warning.

Crashes before a callback reaches disk can be recovered by startup reconciliation.
The initial baseline and an irrecoverable corrupt snapshot can lose historical
discovery knowledge. Queue overflow, an outage beyond twenty-four hours, index
capacity, or an unresolvable library configuration can delay or lose alerts; the
app's own library checks remain the catch-up path. A removal shortly after a
library path change can use the old indexed libraries for up to fifteen minutes.
Observed matching moves are quiet; unobserved changes use the recovery rules.

### Backup and rebuild after indexFull

Reducing the library alone cannot clear the full-index flag. Rebuilding
discards queued notices, device bindings, recovery history and lifecycle
counters. Existing titles import silently.

1. Reduce the total below 200,000 indexed titles and stop Jellyfin.
2. Back up this plugin’s entire data directory under Jellyfin’s plugins
   path, including any legacy files and the complete `v6` directory.
   Keep the snapshot and journal together. Move the original data directory
   intact outside the plugins path. Leave the plugin binaries and separate
   configuration XML in place.
3. Restart Jellyfin and wait for the first comparison. If the plugin page
   says it is waiting for a scan, let the next scheduled scan finish or run
   **Scan All Libraries**. Reopen the page and check the indexed count.
   Reopen JellySee on each device to renew registration and profile bindings.

Restore a backup only with Jellyfin stopped. A missing journal suffix can
look valid if it ends at a record boundary. The snapshot alone can omit
required library or recovery records.

## Trust boundary and privacy

Events send server, item, series, library and event IDs, types, lifecycle
counters, timestamps, eight-byte user hashes and audience bitmaps. Summaries
include a profile ID and presentation key. Binding reports and heartbeats
send registration and profile IDs with their user hashes. Heartbeats also
include administrator hashes, health values, plugin version and boot ID.
The relay sees the server's network address. Hashes are pseudonymous, not
secret. Titles, filenames, paths, ratings, tags and usernames are neither sent nor
logged. Library paths and configuration-directory names are fingerprinted before
local persistence. The secret exists in Jellyfin's administrator-protected plugin
configuration and in Authorization headers, never in journal/outbox/heartbeat
records or static page content.

**The server administrator and any installed plugin DLL share Jellyfin's process
trust. This plugin cannot protect secrets or metadata against either actor.**
Managed checks leave a **check-then-open window for the existing journal** and
other path operations: an actor who can already write Jellyfin's own data
directory could substitute an entry between validation and use. That actor has
the same trust as the server process (the §8 trust-boundary table row), rather
than being a relay or ordinary library user. .NET 9/10 expose no public hardlink
count; existing hardlinks are read only and copied into fresh files before use
as a writable journal. Hardlinks introduced afterward share the same trusted
local-writer limitation. See [state storage and the §8 trust table](docs/state-storage.md)
for the exact guarantees, cleanup bounds and residual races.
The relay cannot choose a destination, path or file through a response. A
compromised publisher can ship executable code: SHA-256 release hashes are a
transparency aid, not authentication. Jellyfin's manifest MD5 checks only corruption.

## Build, tests and release preparation

Run `./build.sh` with the .NET 10 SDK and both .NET 9 and .NET 10 runtimes.
It restores the locked projects, builds both Release DLLs and runs xUnit on
both frameworks in parallel. The compatibility check restores each Jellyfin
package set separately, resolves the plugin's references and exercises the
user lookup on 10.11.0, 10.11.6, 10.11.8, 10.11.9, 10.11.11, 12.0.0 and 12.4.0.
Packaging checks run offline. Tests use fake transports and need no running server.
To prepare archives after a Release build:

```sh
python3 scripts/package.py --version 1.2.0.0 --notes path/to/release-notes.txt
```

The package contains the plugin DLL, `meta.json` and license; it excludes Jellyfin
and all third-party assemblies. The tag-only release workflow validates the project
version, builds/tests with locked NuGet packages, then publishes both ABI archives
and SHA-256 hashes. Release tags reserve revision zero (`x.y.z.0`); the 12
artifact uses revision one (`x.y.z.1`) in its DLL, metadata and manifest, while
both archive filenames use the release tag version. A separate publishing job
updates the manifest using its own Contents write permission. The offline tests
model the ABI filtering and strictly-greater update selection checked against
both Jellyfin source tags; see [the migration notes](docs/abi-migration.md). Actions are pinned to SHAs
from the local Jellyfin reference workflows. The build job has read permission
and no persisted checkout credentials.

Before an actual release, configure protected tags, required reviews on `main`,
and approval on the `release` environment. Arrange the manifest bot's narrowly
scoped branch-protection exception if required. These remote repository controls
cannot be configured in this local-only checkout. Run the plan's real-server
10.11/12 deletion and reference-browsing visibility matrix, the 10,000-addition /
2,000-deletion ≤5% performance gate, and an independent security review before
publishing. Those integration and performance gates were not exercised here. The security
regressions ran on macOS arm64 using managed storage; Linux x64/ARM64, macOS x64
and Windows execution are configured in both CI and the release validation job.
The matrix is `windows-latest` (x64), `windows-11-arm`, `ubuntu-latest` (x64),
`ubuntu-24.04-arm`, `macos-latest` (arm64) and `macos-15-intel` (x64).
Each runs both-framework builds and tests, plus Python packaging
tests. GitHub [retired macos-13](https://github.blog/changelog/2025-09-19-github-actions-macos-13-runner-image-is-closing-down/)
on December 4, 2025; `macos-15-intel` supplies the requested Intel coverage.
[Windows and Linux arm64 runners are available](https://docs.github.com/en/actions/reference/runners/github-hosted-runners)
for public and private repositories. Publishing remains a single Ubuntu job in
the `release` environment and waits for validation. No matrix jobs ran locally;
the local run covers macOS arm64. Both target frameworks compile here without
native storage imports or architecture-specific layouts.
