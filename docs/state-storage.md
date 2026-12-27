# Portable state storage

State storage uses managed .NET 9/10 APIs on Linux x64/ARM64 (including Docker),
macOS and Windows. There are no native imports, numeric open flags, stat layouts
or architecture-dependent file code. The server supplies both the plugin state
directory and the trusted `IApplicationPaths.PluginsPath` root. Tests supply
isolated fixture roots. The state directory must be strictly beneath that root.

## Creation, replacement and append

- Snapshot, replacement journal and quarantine copies use random GUID names
  within the plugin directory and `FileMode.CreateNew`. This fails if an entry
  already exists, including a dangling symbolic link. Unix creation permissions
  are 0600; newly created state directories use 0700. Windows uses inherited
  permissions from Jellyfin's data directory.
- Each replacement is written and flushed with `FileStream.Flush(true)` before
  `File.Move(temp, target, overwrite: true)`. The move replaces a destination
  link entry rather than opening or truncating its target. The same-directory
  rename publishes the snapshot before replacing the journal. No target uses
  `FileMode.Create` or `FileMode.Truncate`.
- Before an existing file is opened for reading, or the retained journal stream
  is used for append, `FileSystemInfo.LinkTarget` and `ReparsePoint` checks reject
  symbolic links, dangling links and reparse points. Directory and Device
  attributes are rejected as files. The named journal length must still match
  the writer before append.
- .NET 9/10 have no public managed file link-count API. Consequently hardlink
  counts cannot be inspected on these targets. Existing files are opened read
  only, then journal recovery copies the valid prefix into a fresh exclusively
  created file before any append. Snapshot and quarantine replacements likewise
  unlink destination hardlinks without modifying their other names. This is
  covered by hardlink regression fixtures; it does not claim hardlink rejection.
- Before each path operation, storage resolves the trusted root and checks it
  against the initially resolved root. It rejects linked state directories and
  linked ancestors below the trusted root, and checks resolved containment.
  OS aliases in ancestors of the trusted root are resolved component by
  component. A substituted directory link causes persistence to fail closed.

The retained journal stream originates from exclusive creation; startup never
opens an existing named journal for write. Managed checks do not establish file
identity by inode/handle. Ordinary same-size file substitutions and concurrent
hardlink creation cannot be ruled out. File flushing is explicit, but .NET does
not provide a portable directory-fsync API: rename durability across power loss
also depends on the host filesystem. Snapshot checksums, complete footers and
journal replay still detect incomplete persisted records.

## Bounded I/O and host startup

`NotificationService.ExecuteAsync` starts with `await Task.Yield()` before any
state/configuration path lookup or I/O. [.NET 9 BackgroundService.StartAsync](https://github.com/dotnet/runtime/blob/v9.0.0/src/libraries/Microsoft.Extensions.Hosting.Abstractions/src/BackgroundService.cs)
calls ExecuteAsync directly and returns after it yields an incomplete task, so a
blocked state open cannot hold Jellyfin 10.11 host startup. .NET 10 additionally
dispatches ExecuteAsync in Task.Run. Minimal-host tests exercise both the installed
.NET 10 implementation and the .NET 9 synchronous-start algorithm invoking the
actual service ExecuteAsync. The suite runs on both target runtimes.

Every journal operation that accesses storage (initialization/recovery, commit,
compaction and DiskBytes) is dispatched to one dedicated background thread.
Each call has a ten-second base deadline. After checking file lengths on
the worker, replay and compaction add one second per 4 MiB, at most 96
additional seconds for the combined input. Ordinary appends, metadata
checks and cleanup retain their original limit. The service's shutdown
token also cancels the caller's wait. Journal handles, including their eventual
disposal, stay on that thread. A timeout abandons calls into that worker and
uncovers its libraries. The supervisor retains a separate ownership token even
if Journal construction fails: it reports `restartRequired` until the operation
and all cleanup complete successfully, then reopens and replays automatically.
Failed cleanup never permits a second writer. Independent ten-minute heartbeats
read the last immutable runtime snapshot, including last-known counters, without
accessing an abandoned journal. Runtime diagnostics are no longer saved in plugin
configuration.

Managed .NET APIs cannot reliably establish that a Unix entry is a regular file:
a FIFO can have `FileAttributes.Normal` and no LinkTarget. Device/ReparsePoint/
Directory checks reject identifiable special entries but are not a regular-file
proof. File length and timestamps are not a proof either; a length query after
open is too late to prevent a FIFO's blocking open. The timeout, rather than
these heuristics, provides containment for both startup and later state reads.

Cancellation cannot interrupt a synchronous managed filesystem open/read. An
abandoned background thread can remain blocked until process exit or until the
filesystem call returns. It is never joined on shutdown; cleanup runs on that
thread if it returns. Cancellation checks prevent later path operations after
abandonment, but an already active call may still finish, including a write.
Normal disposal waits at most ten seconds for handles to close; cancellation
releases that wait immediately. A blocked worker is never replaced while it owns
state, but eventual clean completion permits automatic reopening. Heartbeats and
the diagnostics lane continue independently.

`DiskBytes` now uses refreshed `FileInfo.Length` metadata through the existing
containment/link checks, with no reader open. A FIFO size probe consequently
returns metadata without waiting for a peer. This does not establish regular-file
identity; actual startup/replay reads remain protected by the same deadline.

Every completed I/O failure is supervised, including non-sharing failures.
After cleanup proves ownership released, the service reopens/replays on a new
worker; it never repeats an ambiguous append transaction in place. Retry delays
increase from one second to five minutes and remain cancellable. Callbacks are
disabled and subscriptions removed between sessions; reconciliation recovers
missed changes. Logs are throttled hourly by cause and contain exception type
and HResult only. A successful complete iteration resets retry backoff. One
supervisor-owned monotonic limiter caps all heartbeat attempts at twelve/hour
and honors relay backoff across worker sessions.

Versions 1.1 and 1.2 write delivery state only below `v6/`, retaining the current name to minimize
schema/path churn. It uses the existing binary container and JSON records for
optional add obligations and shared receipt coverage proofs. Import reads only
the released 1.0.1 root layout and classifies its notice provenance as recovery.
Legacy files remain untouched for downgrade. The migration marker is published
only after a complete imported snapshot. A nonempty v6 journal always
takes precedence over a missing or empty marker. So does an existing
snapshot with one exception for interrupted 1.1.x copies. If both marker
and v6 journal are absent or empty, the legacy journal is nonempty and
the two snapshots match byte for byte, import resumes from the legacy
pair. Import reads both files in place and publishes the v6 snapshot
atomically.

On a library rename the plugin writes replacement removal notices with
the new route before recording the index reroute. Older v6 readers can
then reconstruct the same group for a subsequent bulk removal.

Compaction keeps the v6 file limits. After removing cached audiences, it
reserves the exact space for notices and the footer. Excess library and
recovery rows use ordinary v6 journal transactions. Before replacing the
snapshot the writer appends and flushes those keyed replacements to the old
log. After the snapshot is durable it replaces the log with just that suffix.
Replay discards the prefix covered by the snapshot and trailing repetitions
that made no changes. The journal keeps half its capacity free for this
transition. Stop Jellyfin and back up the snapshot and journal together.
The v6 snapshot records no required length for the overflow suffix.
Losing whole trailing transactions can silently lose rows even if the
remaining checksums and snapshot footer validate. A complete inventory must fit a 28 MiB budget charged at 512 bytes
per library plus 69 per location. This leaves space even for 200,000 recovery
rows packed 200 per transaction and the next append. The v4/v5 layouts
and re-add observation fields existed only in unreleased branch commits and have
no compatibility path.

Coverage proofs are shared by content hash across pending notices and tombstone
obligations. At most 5,000 proofs and 64,000 total folder IDs can be retained.
Before admitting a new proof, unreferenced proofs are reclaimed; if the budget
remains full, the callback is still admitted with an empty conservative proof;
the lost authority increments the dropped counter and triggers coverage invalidation
and reconciliation. Existing originals and re-add removal holds remain durable.
Metadata evaluation resolves moves before folding uncovered originals into recovery,
while keeping receipt provenance immutable. Bulk journal replay and the engine
retain the v6 exclusion for pending re-adds inside the move window.
The live worker also waits for a later same-ID restore while a removal is held. See the reliability plan's Decisions
for the downgrade/re-upgrade workflow.

All readers use `FileAccess.Read` and `FileShare.Read | FileShare.Delete`;
new writers retain `ReadWrite` access and `Read | Delete` sharing. No plugin path
opens a reader while a writer to that same file is live. Windows sharing is
bidirectional: such a reader would deny the existing writer's write access.
Metadata probes avoid that conflict without permitting external writers. During
startup rewrite, the old read-only journal is closed after its bounded copy
and before replacement; during compaction, the old writer is closed after
snapshot publication and before journal replacement. Snapshot readers are closed
before deletion during quarantine; no owned handle to an old snapshot or
quarantine destination survives into its overwrite. This avoids relying on
MoveFileEx overwrite of an open destination. Newly created source handles stay
open with Delete sharing during rename, and the replacement journal retains
that exclusively created handle for appends. There is no delete-then-move gap
for any replacement. External destination handles can still cause a recoverable
sharing/move error. Unix rename/unlink permits open handles too; the same close
ordering is used on all platforms. See [FileShare](https://learn.microsoft.com/en-us/dotnet/api/system.io.fileshare)
and [CreateFile sharing rules](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-createfilew).

Unix FIFO regressions cover each active filename during construction, metadata
size probes without an open, timeout health on the dashboard/heartbeat, prompt
host startup, and shutdown cancellation before a much longer I/O deadline. FIFO cases are
skipped on Windows. Portable worker tests verify dedicated background execution,
timeout/cancellation containment and detached cleanup after a blocked call returns.
Reliability regressions cover ownership-gated reopening and independent heartbeat health.

## Temporary-file recovery

Failed snapshot writes and journal/quarantine rewrites dispose the stream and
attempt to unlink their random temporary entry, including when copy or rename
fails. Cleanup never masks the original persistence error. If permissions or a
directory substitution prevent cleanup, the next startup retries it.

Startup examines at most 128 matching entries across these prefixes:
`snapshot.tmp.`, `journal.ndjson.tmp.`, `snapshot.bin.corrupt.tmp.`,
`journal.ndjson.corrupt.tmp.`, `migration.complete.tmp.` and
`diagnostics.ndjson.tmp.`. It only
deletes names ending in exactly a 32-hex-digit GUID. It does not read stale
contents or recurse. Deleting a file symlink or hardlink only removes that entry.
Unexpected directories (including directory reparse points) stop recovery
without traversing them. Nonmatching files and fixed names such as `snapshot.tmp`
are left alone. More than 128 matches stops startup before new state is written;
a subsequent startup can resume reclamation. This bounds each startup's recovery
work and prevents continued writes from accumulating additional temporary files.
A filesystem enumeration may still inspect other directory entries internally.

Successful operations leave only the active journal/snapshot and, if applicable,
one quarantine copy per file. `DiskBytes` reports active journal/snapshot bytes; quarantine
and unreclaimed temporary bytes are not included in that value.

## §8 trust boundary and residual check-then-open window

| Actor | Trust and storage implications |
| --- | --- |
| Relay or ordinary library user | Cannot select a local path or trigger filesystem substitution through a response. Link and directory checks reject pre-existing unsafe state paths. |
| Actor able to write Jellyfin's own data directory (server administrator or installed plugin) | Shares the server process's trust. Can race managed path validation and subsequent open/move/delete, substitute directory entries, or add hardlinks. Storage cannot protect against this actor. |

There is a residual **check-then-open window for the existing journal**: the
link/reparse and containment checks and subsequent managed path use are separate
operations. Although append uses a retained stream from exclusive creation,
checks cannot prevent a local data-directory writer from installing hardlinks or
changing directory entries concurrently. Equivalent windows exist during reads,
creation, rename and cleanup; these APIs are not a race-free directory-handle
sandbox. Exploiting substitution requires write access to Jellyfin's own data
directory, which has the same trust as the server process in the §8 table row.
The data directory must retain Jellyfin's administrator-only permissions.

Regression tests exercise fixed-name links (including dangling links), hardlinks,
quarantine destinations, state-directory/ancestor/root substitution, failed copy
and replacement cleanup, and bounded crash-temporary recovery. They run on macOS
ARM64 here. Both CI and release validation now run the full test suite on
Windows x64/arm64, Linux x64/arm64 and macOS arm64/x64. This local execution does
not establish results for other runners. The matrix builds both frameworks and
executes tests on both .NET 9 and .NET 10.
