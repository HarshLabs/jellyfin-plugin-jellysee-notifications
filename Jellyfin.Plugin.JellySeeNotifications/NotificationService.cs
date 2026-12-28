using System.Collections.Immutable;
using System.Threading.Channels;
using Jellyfin.Plugin.JellySeeNotifications.Core;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellySeeNotifications;

public sealed class NotificationService : BackgroundService
{
    private readonly ILibraryManager library;
    private readonly IJellyfinCompat compat;
    private readonly IServerApplicationHost host;
    private readonly RelayClient relay;
    private readonly ILogger<NotificationService> logger;
    private readonly Func<PluginConfiguration> configuration;
    private readonly Func<(string Directory, string Root)> statePaths;
    private readonly TimeSpan stateIoTimeout;
    private readonly Func<TimeSpan, CancellationToken, Task> stateRetryDelay;
    private readonly TimeProvider timeProvider;
    private readonly LibraryLanes lanes;
    private readonly ITaskManager? tasks;
    private readonly Func<string, string, CancellationToken, StateOwnership, Journal> openJournal;
    private readonly DiagnosticsRing diagnostics;
    private readonly HeartbeatLimiter limiter;
    // The relay's windows span every journal session in this process.
    private readonly Dictionary<string, SendSchedule> schedules = new(StringComparer.Ordinal);
    private readonly Queue<long> sentAt = new(), eventSentAt = new(), bindingSentAt = new();
    private readonly RelayHealth relayHealth;
    // Serialize only the start of a request with configuration publication.
    // Never wait for an HTTP response while holding the lock.
    private Task<SendResult>? StartPost(PluginConfiguration expected, string secret, string route, byte[] body, IEnumerable<string> ids, CancellationToken ct)
    {
        lock (Plugin.Handoff)
        {
            var current = configuration();
            if (!ReferenceEquals(current, expected) || !current.Active || current.RelayOrigin != RelayClient.Origin ||
                (route == "heartbeat" ? current.Secret != secret : !Credentials.Available(current, WallNow).ContainsKey(Identity.Hash(secret)))) return null;
            return relay.Post(current.RelayOrigin, Identity.ServerKey(host.SystemId), secret, route, body, ids, ct);
        }
    }
    private void RecordExchange(string hash, string route, SendResult result)
    {
        if (hash == Identity.Hash(configuration().Secret) && relayHealth.Record(hash, route, result))
            diagnostics.Record(result.ErrorCode);
        ObserveHealth(configuration(), CurrentSnapshot());
    }
    private readonly Channel<Signal> channel;
    private readonly Channel<BindWork> bindQueue = Channel.CreateBounded<BindWork>(64);
    private readonly object bindGate = new();
    private long bindSequence, bindAdmittedThrough;
    private readonly object coverageGate = new();
    private long coverageEpoch;
    private ImmutableArray<LibraryRoot> libraryRoots = [];
    private readonly Dictionary<string, int> signalledAdds = new(StringComparer.Ordinal);
    private ImmutableHashSet<string> covered = ImmutableHashSet<string>.Empty;
    private RuntimeSnapshot snapshot;
    private readonly TaskCompletionSource storageOpened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private AdminSnapshot admins = new([], 0);
    private RuntimeSnapshot CurrentSnapshot()
    {
        var s = Volatile.Read(ref snapshot); var a = Volatile.Read(ref admins);
        return relayHealth.Apply(s with { AdminUserHashes = a.Hashes, AdminStamp = a.At, TooManyUsers = s.TooManyUsers || a.TooManyUsers, ErrorCode = s.ErrorCode == "none" ? a.ErrorCode : s.ErrorCode });
    }
    internal RuntimeSnapshot Snapshot
    {
        get
        {
            var current = CurrentSnapshot();
            return configuration().RelayOrigin == RelayClient.Origin ? current : current with { ErrorCode = "invalidConfiguration" };
        }
    }
    internal Task DiagnosticsStopped => diagnostics.Completion;
    internal ImmutableHashSet<string> CoveredLibraries => Volatile.Read(ref covered);
    private string setupHash = "";
    private long signalSequence;
    private long channelDropped;
    private long reportedDroppedTotal;
    private bool enabled;
    private string error = "none";
    private bool tooManyUsers;
    private sealed record UtcAnchor(long Utc, long Stamp);
    private UtcAnchor utcAnchor;
    private long clockEpoch;
    private sealed record ClockCorrection(string Id, long Delta);
    private ClockCorrection? pendingClockCorrection;
    private long Now { get { var anchor = Volatile.Read(ref utcAnchor); return anchor.Utc + (long)timeProvider.GetElapsedTime(anchor.Stamp).TotalSeconds; } }
    private long WallNow => timeProvider.GetUtcNow().ToUnixTimeSeconds();
    private long Mono => timeProvider.GetTimestamp();
    private sealed record Signal(string Op, string Id, string? Type, string EventId, long At, string Setup, ImmutableHashSet<string> Coverage, long Sequence, string Origin, long ClockEpoch, long Received, string? UnresolvedPath);
    private sealed record BindWork(Binding Binding, TaskCompletionSource<bool> Completion, long Sequence);

    public NotificationService(ILibraryManager library, IJellyfinCompat compat, IServerApplicationHost host, RelayClient relay, ILogger<NotificationService> logger, ITaskManager tasks)
        : this(library, compat, host, relay, logger,
            () => (Plugin.Instance ?? throw new InvalidOperationException()).Configuration,
            () => { var plugin = Plugin.Instance ?? throw new InvalidOperationException(); return (plugin.DataFolderPath, plugin.StateRootPath); },
            StateIoWorker.DefaultTimeout, tasks: tasks) { }
    internal NotificationService(ILibraryManager library, IJellyfinCompat compat, IServerApplicationHost host, RelayClient relay, ILogger<NotificationService> logger,
        Func<PluginConfiguration> configuration, Func<(string Directory, string Root)> statePaths, TimeSpan stateIoTimeout,
        Func<TimeSpan, CancellationToken, Task>? stateRetryDelay = null, TimeProvider? timeProvider = null, ITaskManager? tasks = null, Func<string, string, CancellationToken, StateOwnership, Journal>? openJournal = null)
    {
        this.library = library; this.compat = compat; this.host = host; this.relay = relay; this.logger = logger;
        this.configuration = configuration; this.statePaths = statePaths; this.stateIoTimeout = stateIoTimeout;
        this.openJournal = openJournal ?? ((directory, root, token, owner) => new Journal(directory, root, token, stateIoTimeout, owner, versioned: true));
        this.stateRetryDelay = stateRetryDelay ?? Task.Delay; this.timeProvider = timeProvider ?? TimeProvider.System;
        utcAnchor = new(this.timeProvider.GetUtcNow().ToUnixTimeSeconds(), Mono);
        snapshot = new() { ProgressStamp = Mono };
        this.tasks = tasks;
        string serverKey = Identity.ServerKey(host.SystemId);
        if (compat is JellyfinCompat adapter)
            adapter.AdminRevoked = id => ImmutableInterlocked.Update(ref admins,
                static (a, hash) => a.Hashes.Contains(hash) ? a with { Hashes = a.Hashes.Remove(hash) } : a, Identity.UserHash(serverKey, id));
        lanes = new(compat, serverKey, this.timeProvider, tasks);
        relayHealth = new(this.timeProvider);
        limiter = new(this.timeProvider); diagnostics = new(statePaths, this.timeProvider);
        channel = Channel.CreateBounded<Signal>(new BoundedChannelOptions(State.Capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest }, lost =>
        { CompleteSignal(lost); Interlocked.Increment(ref channelDropped); UncoverLibraries(); });
    }
    private void UncoverLibraries(string? folder = null)
    {
        lock (coverageGate) { coverageEpoch++; Volatile.Write(ref covered, folder is null ? ImmutableHashSet<string>.Empty : covered.Remove(folder)); }
    }
    private bool TryCover(string folder, long epoch)
    {
        lock (coverageGate)
        {
            if (coverageEpoch != epoch || Interlocked.Read(ref channelDropped) != 0) return false;
            Volatile.Write(ref covered, covered.Add(folder)); return true;
        }
    }
    private readonly HashSet<string> dirtyLibraries = new(StringComparer.Ordinal);
    private bool inventoryChanged;
    private HashSet<LibraryRoot> importing = [];
    private enum BaselineWait { None, FirstRefresh, Running }
    private sealed class Baseline(string[] locations)
    {
        public long Version;
        public string[] Locations { get; } = locations;
        public long VerifiedEpoch = -1;
        // When a scan began while this library was already registered.
        public DateTime? Seen;
        public DateTime? Shortcut;
        public bool Refreshed;
        // Jellyfin 12.1+ drops the scan of a library added during another scan,
        // which never reaches the new folder. Only a run that began after the
        // library existed proves that its titles were imported.
        public bool Proves(TaskResult? result) => result is { Status: TaskCompletionStatus.Completed } &&
            (result.EndTimeUtc >= Seen || result.StartTimeUtc > Shortcut);
        public volatile BaselineWait Wait;
        public double Progress;
        public int Position;
    }
    private readonly Dictionary<string, Baseline> baselines = new(StringComparer.Ordinal);
    private void RefreshStarted(object? sender, Jellyfin.Data.Events.GenericEventArgs<IScheduledTaskWorker> args)
    {
        if (args.Argument.ScheduledTask.Key != "RefreshLibrary") return;
        lock (coverageGate)
            foreach (var baseline in baselines.Values)
            {
                baseline.Seen = timeProvider.GetUtcNow().UtcDateTime;
                baseline.Refreshed = false;
                baseline.Version++;
                baseline.Progress = 0;
                if (baseline.Wait == BaselineWait.FirstRefresh) baseline.Wait = BaselineWait.Running;
            }
    }
    private bool refreshEnded;
    private long refreshGeneration;
    private void RefreshEnded(object? sender, TaskCompletionEventArgs args)
    {
        if (args.Task.ScheduledTask.Key != "RefreshLibrary") return;
        lock (coverageGate)
        {
            refreshEnded = true;
            refreshGeneration++;
            foreach (var (id, baseline) in baselines)
            {
                baseline.Refreshed = baseline.Proves(args.Result);
                baseline.Seen = null;
                baseline.Wait = BaselineWait.None;
                baseline.Version++;
                dirtyLibraries.Add(id);
            }
        }
    }
    // Only callbacks affecting an in-flight handoff can invalidate that batch.
    // Other titles keep their own update queue even during a long refresh.
    private readonly Dictionary<string, HashSet<string>> checking = new(StringComparer.Ordinal);
    private void ItemChanged(string id)
    {
        lock (coverageGate)
            if (checking.Values.Any(ids => ids.Contains(id))) lanes.LibraryChanged();
    }
    private readonly Queue<string> updates = new();
    private readonly HashSet<string> queuedUpdates = new(StringComparer.Ordinal);
    private void FolderChanged(BaseItem item)
    {
        lock (coverageGate)
        {
            lanes.LibraryChanged();
            inventoryChanged = true;
            if (dirtyLibraries.Count < 2000) dirtyLibraries.Add(item.Id.ToString("N"));
        }
    }
    private void Added(object? sender, ItemChangeEventArgs e)
    {
        if (!Volatile.Read(ref enabled)) return;
        if (compat.IsTitle(e.Item)) Enqueue("add", e.Item, compat.TitleType(e.Item));
        if (e.Item is CollectionFolder) FolderChanged(e.Item);
    }
    private void Removed(object? sender, ItemChangeEventArgs e)
    {
        if (!Volatile.Read(ref enabled)) return;
        if (compat.TitleType(e.Item) is { } type) { ItemChanged(e.Item.Id.ToString("N")); Enqueue("rm", e.Item, type); }
        if (e.Item is CollectionFolder) FolderChanged(e.Item);
#if NET9_0
        // 10.11 deletes descendants without raising ItemRemoved for them.
        if (e.Item is Series or Season)
            lock (coverageGate)
                foreach (var root in MatchingRoots(e.Item.Path)) dirtyLibraries.Add(root.Id);
#endif
    }
    private void Updated(object? sender, ItemChangeEventArgs e)
    {
        if (!Volatile.Read(ref enabled)) return;
        if (compat.TitleType(e.Item) != null)
        {
            string id = e.Item.Id.ToString("N");
            ItemChanged(id);
            lock (coverageGate)
                if (queuedUpdates.Count < State.IndexCapacity && queuedUpdates.Add(id)) updates.Enqueue(id);
        }
        if (e.Item is CollectionFolder) FolderChanged(e.Item);
    }
    private void Enqueue(string op, BaseItem item, string? type)
    {
        lock (coverageGate)
        {
            string id = item.Id.ToString("N");
            string? unresolved = null;
            var roots = MatchingRoots(item.Path).ToArray();
            var authority = covered;
            foreach (var root in roots)
                if (root.Resolved && !importing.Contains(root) && baselines.GetValueOrDefault(root.Id)?.VerifiedEpoch == coverageEpoch)
                    authority = authority.Add(root.Id);
            string origin = roots.Length != 0 && roots.All(r => r.Resolved && authority.Contains(r.Id)) ? "live" : "recovery";
            if (op == "add")
            {
                if (DuringImport(roots)) return;
                if (roots.Length == 0 && !string.IsNullOrEmpty(item.Path))
                {
                    unresolved = item.Path;
                    inventoryChanged = true;
                }
                signalledAdds[id] = signalledAdds.GetValueOrDefault(id) + 1;
            }
            var signal = new Signal(op, id, type, Identity.EventId(), Now, Volatile.Read(ref setupHash), authority,
                ++signalSequence, origin, clockEpoch, Mono, unresolved);
            if (!channel.Writer.TryWrite(signal)) CompleteSignal(signal);
        }
    }
    // Pure in-memory path matching captures the library at receipt without calling Jellyfin.
    // Roots never enter persistence, wire DTOs, logs or diagnostics.
    private IEnumerable<LibraryRoot> MatchingRoots(string? path)
    {
        if (string.IsNullOrEmpty(path)) yield break;
        string normalized = path.Replace('\\', '/').TrimEnd('/');
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var root in libraryRoots)
        {
            string prefix = root.Path.Replace('\\', '/').TrimEnd('/');
            if (normalized.Equals(prefix, comparison) || normalized.StartsWith(prefix + "/", comparison)) yield return root;
        }
    }
    // Historical callbacks belong to the baseline. If one arrives after
    // the ID query, require a fresh snapshot before sealing that baseline.
    private bool DuringImport(LibraryRoot[] roots)
    {
        if (roots.Length == 0 || !roots.All(r => !r.Resolved || importing.Contains(r))) return false;
        foreach (var root in roots)
        {
            if (root.Resolved) baselines[root.Id].Version++;
            else inventoryChanged = true;
        }
        return true;
    }
    private void CompleteSignal(Signal signal)
    {
        if (signal.Op != "add") return;
        lock (coverageGate)
        {
            if (!signalledAdds.TryGetValue(signal.Id, out int count)) return;
            if (count <= 1) signalledAdds.Remove(signal.Id); else signalledAdds[signal.Id] = count - 1;
        }
    }
    private bool HasSignalledAdd(string id) { lock (coverageGate) return signalledAdds.ContainsKey(id); }
    private sealed class PendingSignalOwner(NotificationService service, Queue<Signal> signals) : IDisposable
    {
        public void Dispose() { foreach (var signal in signals) service.CompleteSignal(signal); }
    }
    private void SetError(string cause)
    {
        if (!CauseCodes.Allowed.Contains(cause)) cause = "adapterUnavailable";
        if (cause == "tooManyUsers") tooManyUsers = true;
        if (cause != error) { error = cause; diagnostics.Record(cause); }
    }
    public HealthResponse Health()
    {
        var config = configuration(); var s = CurrentSnapshot();
        return new(config.Active && config.RelayOrigin == RelayClient.Origin && s.SetupHash == Identity.Hash(config.Secret) && Heartbeat.Healthy(s, timeProvider, lanes.Stuck) ? "healthy" : "not", Identity.Hash(config.Secret));
    }
    private readonly Lock statusGate = new();
    private long? notWorkingSince;
    private string observedSetup = "";

    private long? ObserveHealth(PluginConfiguration config, RuntimeSnapshot status)
    {
        lock (statusGate)
        {
            if (observedSetup != status.SetupHash) { observedSetup = status.SetupHash; notWorkingSince = null; }
            if (!config.Active || config.RelayOrigin == RelayClient.Origin && Heartbeat.Healthy(status, timeProvider, lanes.Stuck))
                return notWorkingSince = null;
            return notWorkingSince ??= WallNow;
        }
    }

    public object Diagnostics()
    {
        var config = configuration();
        var status = Snapshot;
        string hash = Identity.Hash(config.Secret);
        return new
        {
            status, health = Health().Health, causes = diagnostics.Read(),
            lastContact = relayHealth.LastContact(hash),
            notWorkingSince = ObserveHealth(config, status),
            pendingCount = status.PendingCount,
            readyAge = Heartbeat.Age(timeProvider, status.OldestReadyStamp),
            additionAge = Heartbeat.Age(timeProvider, status.OldestAdditionStamp),
            newerState = status.NewerState, readFailed = config.ReadFailed,
            applying = status.SetupHash != hash && !status.StorageUnavailable,
            stalled = lanes.Stalled
        };
    }
    public async Task<bool> Bind(string registration, string profile, string userHash, CancellationToken ct)
    {
        var config = configuration();
        if (!config.Active || !Identity.IsId(registration) || !Binding.ValidProfile(profile)) return false;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (bindGate)
        {
            long sequence = bindSequence + 1;
            if (!bindQueue.Writer.TryWrite(new(new(registration, profile, userHash, Identity.Hash(config.Secret), Now), completion, sequence))) return false;
            Interlocked.Exchange(ref bindSequence, sequence);
        }
        try { return await completion.Task.WaitAsync(TimeSpan.FromSeconds(15), ct); }
        catch (TimeoutException) { return false; }
        finally { completion.TrySetResult(false); }
    }
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Yield();
        // The heartbeat task is supervisor-owned and outlives every journal session.
        var heartbeat = HeartbeatLoop(ct);
        int failures = 0;
        Dictionary<string, long> logged = new(StringComparer.Ordinal);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var ownership = new StateOwnership();
                try
                {
                    var paths = statePaths();
                    using var journal = openJournal(paths.Directory, paths.Root, ct, ownership);
                    await RunJournal(journal, ct, () => failures = 0);
                    if (!ct.IsCancellationRequested) throw new StatePersistenceException(new IOException());
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (ct.IsCancellationRequested) break;
                    Volatile.Write(ref enabled, false); UncoverLibraries();
                    SetError("stateUnavailable");
                    Volatile.Write(ref snapshot, Volatile.Read(ref snapshot) with { StorageUnavailable = true, NewerState = ex is NewerStateException, ErrorCode = error, RestartRequired = !ownership.CanRestart });
                    storageOpened.TrySetResult();
                    ObserveHealth(configuration(), CurrentSnapshot());
                    string cause = StateFailure.Cause(ex).GetType().FullName ?? "Exception";
                    if (!logged.TryGetValue(cause, out long last) || timeProvider.GetElapsedTime(last) >= TimeSpan.FromHours(1))
                    { try { logger.LogError("[JellySee Notifications] State unavailable (stateUnavailable); exceptionType={ExceptionType}; hResult={HResult:X8}", cause, StateFailure.Cause(ex).HResult); } catch (Exception loggingError) when (loggingError is not OutOfMemoryException) { } logged[cause] = Mono; }
                }
                finally
                {
                    Volatile.Write(ref enabled, false); UncoverLibraries();
                    if (tasks != null) { tasks.TaskExecuting -= RefreshStarted; tasks.TaskCompleted -= RefreshEnded; }
                    library.ItemAdded -= Added; library.ItemRemoved -= Removed; library.ItemUpdated -= Updated;
                }
                // No second writer, even if construction failed before returning a Journal.
                while (!ownership.CanRestart && !ct.IsCancellationRequested)
                {
                    SetError("restartRequired");
                    Volatile.Write(ref snapshot, Volatile.Read(ref snapshot) with { RestartRequired = true, StorageUnavailable = true, ErrorCode = "restartRequired" });
                    await stateRetryDelay(TimeSpan.FromSeconds(1), ct);
                }
                if (ct.IsCancellationRequested) break;
                failures = Math.Min(failures + 1, 10);
                await stateRetryDelay(TimeSpan.FromSeconds(Math.Min(300, 1 << (failures - 1))), ct);
            }
        }
        finally
        {
            try { await heartbeat; } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            lanes.Dispose(); diagnostics.Dispose();
            while (bindQueue.Reader.TryRead(out var binding)) binding.Completion.TrySetResult(false);
        }
    }
    private async Task HeartbeatLoop(CancellationToken ct)
    {
        try { await storageOpened.Task.WaitAsync(TimeSpan.FromSeconds(30), timeProvider, ct); }
        catch (TimeoutException) { /* The supervisor must report a blocked open. */ }
        bool retry = false;
        long? lastAttempt = null; string lastState = ""; int offset = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var config = configuration(); var s = CurrentSnapshot();
                string state = Identity.Hash(config.Secret) + ":" + s.RestartRequired + ":" + s.StorageUnavailable + ":" + lanes.Stuck;
                bool scheduled = lastAttempt is null || timeProvider.GetElapsedTime(lastAttempt.Value) >= TimeSpan.FromMinutes(retry ? 5 : 10);
                bool transition = state != lastState && (lastAttempt is null || timeProvider.GetElapsedTime(lastAttempt.Value) >= TimeSpan.FromMinutes(5));
                if (config.Active && config.RelayOrigin == RelayClient.Origin && (scheduled || transition) && limiter.TryAcquire())
                {
                    lastAttempt = Mono; lastState = state;
                    try
                    {
                        var previous = Volatile.Read(ref admins);
                        var sample = await lanes.Admins(ct);
                        var hashes = sample.Hashes;
                        bool overflow = hashes.Length > 64;
                        // A revocation can arrive even after roster enumeration, before publication.
                        AdminSnapshot next = new(overflow ? [] : hashes, sample.At, overflow, overflow ? "tooManyUsers" : "none");
                        if (!ReferenceEquals(Interlocked.CompareExchange(ref admins, next, previous), previous)) throw new LibraryPendingException();
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (LibraryPendingException)
                    {
                        if (!lanes.Stuck) ImmutableInterlocked.Update(ref admins, static a => a with { ErrorCode = "none" });
                    }
                    catch (TooManyUsersException) { Volatile.Write(ref admins, new([], Mono, true, "tooManyUsers")); }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    { string cause = ex is LibraryCallException ? "requiredCallTimeout" : "itemEvaluationFailed"; ImmutableInterlocked.Update(ref admins, a => a with { ErrorCode = cause }); diagnostics.Record(cause); }
                    s = CurrentSnapshot();
                    string hash = Identity.Hash(config.Secret);
                    var bindings = s.Bindings.Where(b => b.SetupHash == hash).ToArray();
                    var report = bindings.Skip(offset).Take(32).ToArray();
                    byte[] body = Heartbeat.Encode(host.SystemId, s with { ErrorCode = lanes.Stalled ? "jellyfinStalled" : lanes.Stuck ? "libraryStalled" : s.ErrorCode }, timeProvider, lanes.Stuck, report);
                    var post = StartPost(config, config.Secret, "heartbeat", body, [], ct);
                    if (post == null) { lastAttempt = null; continue; }
                    var result = await post;
                    retry = !result.Success;
                    RecordExchange(hash, "heartbeat", result);
                    if (result.Success) { offset = bindings.Length == 0 ? 0 : (offset + report.Length) % bindings.Length; Interlocked.Exchange(ref reportedDroppedTotal, s.DroppedTotal); }
                    else limiter.Backoff(result.RetryAfter ?? TimeSpan.FromMinutes(5));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { /* Keep last-known counters and retry on the independent timer. */ }
            await Task.Delay(TimeSpan.FromSeconds(1), timeProvider, ct);
        }
    }
    private void PersistClockCorrection(Journal journal)
    {
        if (pendingClockCorrection is not { } correction) return;
        if (journal.State.Health.ClockCorrectionId != correction.Id)
        {
            // Publishing all deadlines with the fence in a single v6 snapshot
            // prevents a crash from applying a partial or double correction.
            journal.State.RebaseClock(correction.Id, correction.Delta);
            journal.Compact();
        }
        pendingClockCorrection = null;
    }
    private async Task RunJournal(Journal journal, CancellationToken ct, Action healthy)
    {
        PersistClockCorrection(journal);
        lanes.NewSession();
        lock (coverageGate) checking.Clear();
        var engine = new Engine(journal, lanes, Identity.ServerKey(host.SystemId), timeProvider, ct);
        SetError(journal.RecoveredCorruption || error is "stateUnavailable" or "restartRequired" ? "stateRecovered" : "none");
        Volatile.Write(ref snapshot, Volatile.Read(ref snapshot) with { BootId = Identity.EventId(), NewerState = false, RestartRequired = false, StorageUnavailable = false, ErrorCode = error, UncoveredStamp = Mono, OutboxDepth = journal.State.Notices.Values.Count(n => n.Stage == "outbox"), IndexCount = journal.State.Index.Count, Dropped = journal.State.Health.Dropped - journal.State.Health.ReportedDropped, DroppedTotal = journal.State.Health.Dropped, LastAckAt = journal.State.Health.LastAckAt, IndexFull = journal.State.Health.IndexFull, Bindings = journal.State.Bindings.Values.ToImmutableArray() });
        storageOpened.TrySetResult();
        lock (coverageGate) { libraryRoots = []; importing.Clear(); baselines.Clear(); }
        if (tasks != null) { tasks.TaskExecuting += RefreshStarted; tasks.TaskCompleted += RefreshEnded; }
        library.ItemAdded += Added; library.ItemRemoved += Removed; library.ItemUpdated += Updated;
        var reconciliation = new ReconcileQueue();
        var retryAtInventory = new HashSet<string>(StringComparer.Ordinal);
        engine.AdditionLost = lost =>
        {
            // A pending admission can precede its first metadata sample. With
            // no known route, any library could rediscover it as a fresh add.
            if (lost.Folders.Length == 0)
            {
                UncoverLibraries();
                reconciliation.Request();
            }
            else foreach (string folder in lost.Folders)
            {
                UncoverLibraries(folder);
                reconciliation.Request(folder);
            }
            SetError("channelDropped");
        };
        string? retryFirst = null;
        var failedBaselines = new HashSet<string>(StringComparer.Ordinal);
        Scan? scan = null;
        DailyAudit? audit = null;
        var pendingSignals = new Queue<Signal>();
        using var pendingOwner = new PendingSignalOwner(this, pendingSignals);
        var removedThrough = new Dictionary<string, long>(StringComparer.Ordinal);
        var batchStarted = new Dictionary<string, long>(StringComparer.Ordinal);
        var reportedBindings = new HashSet<string>(StringComparer.Ordinal);
        var refreshBindings = new HashSet<string>(StringComparer.Ordinal);
        var resolvedBindings = new HashSet<string>(StringComparer.Ordinal);
        var candidates = new Dictionary<string, Binding>(StringComparer.Ordinal);
        var recoveryBarriers = new Dictionary<string, (long Through, string Setup, HashSet<string> Keys)>(StringComparer.Ordinal);
        var bindWaiters = new Dictionary<string, List<TaskCompletionSource<bool>>>(StringComparer.Ordinal);
        using var pendingBindings = new PendingBindingOwner(bindWaiters);
        void AwaitReport(Binding b, TaskCompletionSource<bool> completion)
        {
            string key = ReportKey(b);
            if (!bindWaiters.TryGetValue(key, out var waiters)) bindWaiters[key] = waiters = [];
            waiters.Add(completion);
        }
        var bindingReportOrder = new Dictionary<string, long>(StringComparer.Ordinal);
        long reportOrder = 0;
        static string ReportKey(Binding b) => b.Key + ":" + b.Profile + ":" + b.UserHash;
        string configStamp = "";
        long? inventoryAt = null, reconcileAt = null, readyAt = null, libraryAt = null;
        long? oldestStamp = null, uncoveredStamp = Mono, rosterFailure = null;
        string? oldestId = null;
        int emptyPolls = 0;
        long inventoryThrough = 0;
        long? inventoryStartedThrough = null;
        long inventoryGeneration = 0;
        Dictionary<string, Library>? lastInventory = null;
        var accessGeneration = lanes.Generation;
        bool readyRequested = false, inventoryComplete = false;
        HashSet<string> readingUpdates = new(StringComparer.Ordinal);
        bool Due(long? at, double seconds) => at is null || timeProvider.GetElapsedTime(at.Value).TotalSeconds >= seconds;
        await IterationLoop.Run(async () =>
        {
            long slice = Mono;
            lanes.BeginSlice(slice);
            engine.BudgetAvailable = () => timeProvider.GetElapsedTime(slice) < TimeSpan.FromSeconds(2);
            long now = Now; var config = configuration();
            var credentials = Credentials.Available(config, WallNow);
            bool configured = config.Active;
            if (configured || !config.ReadFailed && credentials.Count > 0)
                engine.PruneSetups(credentials.Keys.ToHashSet(StringComparer.Ordinal));
            string stamp = Identity.Hash(config.Enabled + ":" + config.RelayOrigin + ":" + config.Secret);
            void Uncover(string cause, string? folder = null)
            {
                SetError(cause); UncoverLibraries(folder);
                if (configured) uncoveredStamp ??= Mono;
                if (folder == null) reconciliation.Request();
                else retryAtInventory.Add(folder);
                if (configured) engine.BeginRecovery(Identity.Hash(config.Secret), now);
            }
            bool rosterPending = false;
            string[]? Roster()
            {
                try
                {
                    var values = lanes.Users(slice);
                    rosterFailure = null;
                    tooManyUsers = false;
                    if (error == "tooManyUsers" || inventoryComplete && journal.State.Libraries.Count == 0 &&
                        !lanes.Stuck && error is "libraryStalled" or "jellyfinStalled" or "requiredCallTimeout") SetError("none");
                    return values;
                }
                catch (LibraryPendingException) { rosterPending = true; }
                catch (TooManyUsersException) { SetError("tooManyUsers"); }
                catch (LibraryCallException) { Uncover("requiredCallTimeout"); }
                catch (Exception ex) when (engine.LookupFailed(ex))
                {
                    if (rosterFailure is null) diagnostics.Record("adapterUnavailable");
                    rosterFailure ??= Mono;
                }
                return null;
            }
            if (Math.Abs(WallNow - now) > 120)
            {
                long corrected = WallNow, delta = corrected - now;
                pendingClockCorrection = new(Identity.EventId(), delta);
                lock (coverageGate) { Volatile.Write(ref utcAnchor, new(corrected, Mono)); clockEpoch++; UncoverLibraries(); }
                now = corrected;
                PersistClockCorrection(journal);
                lanes.NewSession(); inventoryStartedThrough = null; engine.InvalidateAudienceCursors(); scan = null; inventoryComplete = false; inventoryAt = null;
                Uncover("reconcileFailed"); reconcileAt = null;
            }
            if (stamp != configStamp)
            {
                configStamp = stamp; Volatile.Write(ref setupHash, Identity.Hash(config.Secret));
                engine.CurrentSetup = setupHash;
                Volatile.Write(ref enabled, configured); inventoryAt = null; reconcileAt = null;
                foreach (var schedule in schedules.Values)
                {
                    schedule.Request = null;
                    schedule.Deferred.Clear();
                    schedule.Next = 0;
                }
                lanes.InvalidateAccess();
                lock (coverageGate) checking.Clear();
                uncoveredStamp = configured ? Mono : null;
                inventoryComplete = false; Uncover("none");
            }
            long acknowledgedDrops = Interlocked.Read(ref reportedDroppedTotal);
            if (acknowledgedDrops > journal.State.Health.ReportedDropped && acknowledgedDrops <= journal.State.Health.Dropped) journal.Commit(new Change { Kind = "health", Health = journal.State.Health with { ReportedDropped = acknowledgedDrops } });
            long lost = Interlocked.Exchange(ref channelDropped, 0);
            if (lost != 0) { Uncover("channelDropped"); journal.Commit(new Change { Kind = "health", Health = journal.State.Health with { Dropped = journal.State.Health.Dropped + lost } }); reconcileAt = null; scan = null; }
            for (int admitted = 0; admitted < 8 && timeProvider.GetElapsedTime(slice) < TimeSpan.FromMilliseconds(250) && engine.BudgetAvailable() && bindQueue.Reader.TryRead(out var bind); admitted++)
            {
                bindAdmittedThrough = bind.Sequence;
                if (bind.Completion.Task.IsCompleted) continue;
                foreach (var barrier in recoveryBarriers.Values)
                    if (bind.Sequence <= barrier.Through && bind.Binding.SetupHash == barrier.Setup) barrier.Keys.Add(ReportKey(bind.Binding));
                try
                {
                    var prior = candidates.GetValueOrDefault(bind.Binding.Key) ?? journal.State.Bindings.GetValueOrDefault(bind.Binding.Key);
                    if (prior is not null && (prior.UserHash != bind.Binding.UserHash || candidates.ContainsKey(prior.Key) && prior.Profile != bind.Binding.Profile))
                    { bind.Completion.TrySetResult(false); continue; }
                    // Candidates cannot replace a durable approval until the relay accepts them.
                    // Repeat approvals still require a fresh, rate-limited binding report.
                    if (prior is not null && prior.Profile == bind.Binding.Profile && !candidates.ContainsKey(prior.Key))
                    {
                        resolvedBindings.Remove(ReportKey(prior)); refreshBindings.Add(ReportKey(prior));
                        AwaitReport(prior, bind.Completion); continue;
                    }
                    candidates[bind.Binding.Key] = bind.Binding with { Sequence = journal.State.Seq + 1 };
                    resolvedBindings.Remove(ReportKey(bind.Binding));
                    reportedBindings.Remove(ReportKey(bind.Binding));
                    AwaitReport(bind.Binding, bind.Completion);
                }
                catch { bind.Completion.TrySetResult(false); throw; }
            }
            while (pendingSignals.Count < State.Capacity && channel.Reader.TryRead(out var signal)) pendingSignals.Enqueue(signal);
            int signals = Math.Min(250, pendingSignals.Count);
            for (int i = 0; i < signals && pendingSignals.Count != 0 && engine.BudgetAvailable(); i++)
            {
                var signal = pendingSignals.Dequeue();
                if (signal.Op == "add" && signal.Sequence < removedThrough.GetValueOrDefault(signal.Id)) { CompleteSignal(signal); continue; }
                bool retry = false;
                try
                {
                    string origin = signal.Origin;
                    bool correctedSignal = signal.ClockEpoch != Interlocked.Read(ref clockEpoch);
                    long receivedAt = correctedSignal ? Math.Max(0, now - (long)timeProvider.GetElapsedTime(signal.Received).TotalSeconds) : signal.At;
                    if (signal.Op == "add")
                    {
                        if (signal.UnresolvedPath is { } path)
                        {
                            lock (coverageGate)
                            {
                                if (signal.Sequence > inventoryThrough)
                                { pendingSignals.Enqueue(signal); retry = true; continue; }
                                if (DuringImport(MatchingRoots(path).ToArray())) continue;
                            }
                        }
                        if (journal.State.Notices.Values.Any(n => n.Op == "add" && n.Id == signal.Id && n.Life == engine.Life(signal.Id))) continue;
                        // Admit before any metadata call. AdvanceAdds owns evaluation and replay.
                        lanes.Invalidate(signal.Id);
                        if (!engine.QueueAdd(signal.Id, signal.Type!, signal.EventId, receivedAt, signal.Setup, origin,
                            correctedSignal, signal.Coverage.Order(StringComparer.Ordinal).ToArray()))
                        { Uncover("channelDropped"); reconcileAt = null; scan = null; }
                        else scan?.Known.Add(signal.Id);
                        readyRequested = true;
                    }
                    else if (signal.Op == "rm")
                    {
                        removedThrough[signal.Id] = signal.Sequence; lanes.Invalidate(signal.Id); readingUpdates.Remove(signal.Id);
                        var removedFolders = journal.State.Index.TryGetValue(signal.Id, out var title) ? title.Folders : engine.HeldRemoval(signal.Id, signal.Setup)?.Folders;
                        if (removedFolders is null || removedFolders.Length == 0 || !removedFolders.All(signal.Coverage.Contains)) origin = "recovery";
                        engine.Remove(signal.Id, signal.EventId, receivedAt, signal.Setup, origin, correctedSignal); scan?.Known.Remove(signal.Id);
                    }
                }
                catch (LibraryPendingException) { pendingSignals.Enqueue(signal); retry = true; }
                catch (LibraryCallException) { Uncover("requiredCallTimeout"); pendingSignals.Enqueue(signal); retry = true; }
                finally { if (!retry) CompleteSignal(signal); }
            }
            var pendingIds = pendingSignals.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            foreach (string id in removedThrough.Keys.Where(id => !pendingIds.Contains(id)).ToArray()) removedThrough.Remove(id);
            if (configured)
            {
                lock (coverageGate)
                {
                    if (refreshEnded) { readyRequested = true; refreshEnded = false; }
                    if (inventoryChanged) inventoryAt = null;
                    foreach (string id in dirtyLibraries) reconciliation.Request(id);
                    dirtyLibraries.Clear();
                    // A second event during a read invalidates that sample too.
                    for (int i = 0; i < 250 && readingUpdates.Count < State.Capacity && updates.TryDequeue(out var id); i++)
                    {
                        queuedUpdates.Remove(id);
                        lanes.Invalidate(id);
                        readingUpdates.Add(id);
                    }
                }
                List<Title> refreshed = [];
                foreach (string id in readingUpdates.Take(250).ToArray())
                {
                    if (!engine.BudgetAvailable()) break;
                    try
                    {
                        if (journal.State.Notices.Values.Any(n => n.Id == id && n.Stage == "pendingAdd"))
                        {
                            engine.AdvanceAdds(now, code => { if (code == "requiredCallTimeout") Uncover(code); else SetError(code); }, id);
                            readyRequested = true;
                        }
                        else if (journal.State.Index.ContainsKey(id) && lanes.Read(id, now, now) is { } item)
                            refreshed.Add(item.Title);
                    }
                    catch (LibraryPendingException) { continue; }
                    catch (LibraryCallException) { Uncover("requiredCallTimeout"); }
                    catch (Exception ex) when (engine.LookupFailed(ex))
                    { diagnostics.Record("adapterUnavailable"); }
                    readingUpdates.Remove(id);
                }
                engine.IndexMany(refreshed, journal.State.Seq);
                bool refreshAdvanced = false;
                if (Due(inventoryAt, 120) && engine.BudgetAvailable())
                {
                    try
                    {
                        if (inventoryStartedThrough == null)
                        {
                            lock (coverageGate)
                            {
                                inventoryChanged = false;
                                inventoryStartedThrough = signalSequence;
                                inventoryGeneration = refreshGeneration;
                            }
                        }
                        var (view, result) = lanes.Inventory(baselines.Values.Any(b => b.Wait == BaselineWait.Running), lastInventory);
                        long through = inventoryStartedThrough.Value;
                        inventoryStartedThrough = null;
                        var previous = journal.State.Libraries.Values.Select(l => baselines.TryGetValue(l.Id, out var open)
                            ? l with { Locations = open.Locations } : l).ToArray();
                        var poll = InventoryRules.Evaluate(previous, view.Libraries, true, emptyPolls);
                        emptyPolls = poll.EmptyPolls;
                        if (poll.Complete)
                        {
                            var byId = poll.Current.ToDictionary(l => l.Id, StringComparer.Ordinal);
                            var roots = view.Roots.Where(r => byId.ContainsKey(r.Id)).ToImmutableArray();
                            var mapped = roots.Where(r => r.Resolved).ToLookup(r => r.Id);
                            var changed = previous.Where(old => !byId.TryGetValue(old.Id, out var next) ||
                                old.DirectoryKey != next.DirectoryKey || !old.Locations.SequenceEqual(next.Locations)).ToArray();
                            var entering = new HashSet<LibraryRoot>();
                            foreach (var next in poll.Current.Where(l => !l.BaselineComplete))
                            {
                                var prior = journal.State.Libraries.GetValueOrDefault(next.DirectoryKey);
                                var sealedRoots = prior != null && (prior.BaselineComplete || prior.CoveredUntil > 0)
                                    ? prior.Locations.ToHashSet(StringComparer.Ordinal) : [];
                                entering.UnionWith(mapped[next.Id].Where(r => !sealedRoots.Contains(Identity.Hash(r.Path))));
                            }
                            lock (coverageGate)
                            {
                                // A task can finish between the history read and registration.
                                // Discard the older result and inventory together.
                                if (inventoryGeneration != refreshGeneration) throw new LibraryPendingException();
                                lastInventory = byId;
                                var worker = lanes.RunningRefresh;
                                foreach (var (id, baseline) in baselines)
                                {
                                    if (baseline.Wait != BaselineWait.Running) continue;
                                    if (worker == null)
                                    {
                                        // The completion callback was missed.
                                        baseline.Refreshed = baseline.Proves(result);
                                        baseline.Wait = BaselineWait.None;
                                        baseline.Seen = null;
                                        baseline.Version++;
                                        reconciliation.Request(id);
                                    }
                                    else if (worker.CurrentProgress is double value && value > baseline.Progress)
                                    {
                                        baseline.Progress = value;
                                        refreshAdvanced = true;
                                    }
                                }
                                inventoryThrough = through;
                                libraryRoots = roots;
                                foreach (var old in changed)
                                {
                                    var next = byId.GetValueOrDefault(old.Id);
                                    if (next is { BaselineComplete: false } && !old.BaselineComplete &&
                                        old.Locations.SequenceEqual(next.Locations) && !poll.Removed.Contains(old))
                                    {
                                        if (scan?.Library.Id == old.Id) scan.Library = next;
                                        continue;
                                    }
                                    UncoverLibraries(old.Id);
                                    baselines.Remove(old.Id);
                                    if (scan?.Library.Id == old.Id) scan = null;
                                }
                                importing = entering;
                                foreach (var next in poll.Current)
                                {
                                    string id = next.Id;
                                    if (next.BaselineComplete || baselines.ContainsKey(id)) continue;
                                    var baseline = new Baseline(next.Locations)
                                    {
                                        Shortcut = view.NewestShortcutUtc.TryGetValue(next.DirectoryKey, out var newest) ? newest : null
                                    };
                                    baseline.Refreshed = worker == null && baseline.Proves(result);
                                    baselines.Add(id, baseline);
                                }
                            }
                            foreach (string id in retryAtInventory) reconciliation.Request(id);
                            retryAtInventory.Clear();
                            inventoryComplete = true;
                            if (error == "inventoryIncomplete") SetError("none");
                            if (ReconcileInventory(journal, engine, poll, now, setupHash))
                            {
                                lanes.LibraryChanged();
                                failedBaselines.RemoveWhere(id => !byId.ContainsKey(id));
                                reconcileAt = null;
                            }
                        }
                        else { inventoryComplete = false; Uncover("inventoryIncomplete"); }
                        inventoryAt = Mono;
                    }
                    catch (LibraryPendingException) { }
                    catch (Exception ex) when (engine.LookupFailed(ex)) { inventoryStartedThrough = null; emptyPolls = 0; inventoryComplete = false; Uncover("inventoryIncomplete"); inventoryAt = Mono; }
                }
                if (Due(reconcileAt, 900)) { reconciliation.Request(); reconcileAt = Mono; }
                bool inventoryPending = Due(inventoryAt, 120) || Volatile.Read(ref inventoryChanged);
                bool CanCompare(Library l) => !retryAtInventory.Contains(l.Id) &&
                    (!baselines.TryGetValue(l.Id, out var open) || open.Wait == BaselineWait.None ||
                        open.Wait == BaselineWait.FirstRefresh && (l.CoveredUntil > 0 || open.VerifiedEpoch != coverageEpoch));
                if (!inventoryPending && scan is null && !lanes.Stuck && Due(libraryAt, 5) &&
                    ((retryFirst == null ? null : journal.State.Libraries.Values.FirstOrDefault(l => l.Id == retryFirst && CanCompare(l)))
                        ?? reconciliation.Next(journal.State.Libraries.Values.Where(CanCompare))) is { } folder)
                {
                    long changes;
                    lock (coverageGate)
                    {
                        var baseline = baselines.GetValueOrDefault(folder.Id);
                        changes = baseline?.Version ?? 0;
                        if (baseline?.Wait == BaselineWait.FirstRefresh) baseline.Wait = BaselineWait.None;
                    }
                    bool retrying = retryFirst == folder.Id;
                    retryFirst = null;
                    scan = new(folder, journal.State.Seq, journal.State, Volatile.Read(ref covered).Contains(folder.Id),
                        Interlocked.Read(ref coverageEpoch), changes) { Retried = retrying };
                    libraryAt = Mono;
                }
                // An initial baseline can take hours. Only new progress counts:
                // retrying a failed prefix must not hide a stalled installation.
                var activeScan = scan;
                if (!inventoryPending && scan is not null && (inventoryComplete || scan.Library.BaselineComplete) && engine.BudgetAvailable())
                {
                    try
                    {
                        if (scan.Candidates is null) scan.Compare(lanes.Ids(scan.Library.Id, scan.PassId), journal.State);
                        if (scan.Position < scan.Candidates!.Length)
                        {
                            scan.Batch ??= lanes.ReadBatch(scan.PassId, scan.Candidates, scan.Position,
                                Math.Min(100, scan.Candidates.Length - scan.Position), now);
                            List<Title> titles = [];
                            while (scan.BatchPosition < scan.Batch.Length && engine.BudgetAvailable())
                            {
                                string id = scan.Candidates[scan.Position];
                                var read = scan.Batch[scan.BatchPosition++];
                                var item = read.Item;
                                bool missing = scan.Position++ >= scan.MissingStart;
                                if (journal.State.Tombstones.TryGetValue(id, out var tomb) && tomb.Seq > scan.StartSeq) continue;
                                string origin = scan.WasCovered && now - scan.Library.CoveredUntil <= 1800 &&
                                    Volatile.Read(ref covered).Contains(scan.Library.Id) ? "live" : "recovery";
                                if (missing)
                                {
                                    if (!journal.State.Index.TryGetValue(id, out var currentTitle) || currentTitle.Seq > scan.StartSeq ||
                                        !currentTitle.Folders.Contains(scan.Library.Id) || HasSignalledAdd(id)) continue;
                                    if (item is null) engine.Remove(id, Identity.EventId(), now, setupHash, origin);
                                    else titles.Add(item.Title);
                                }
                                else if (item != null)
                                {
                                    if (!scan.Library.BaselineComplete) titles.Add(item.Title);
                                    else if (!scan.Known.Contains(id) && !HasSignalledAdd(id) && !journal.State.Health.IndexFull)
                                    {
                                        lanes.Remember(id, read);
                                        engine.QueueAdd(id, item.Title.Type, Identity.EventId(), now, setupHash, origin);
                                        scan.Known.Add(id); readyRequested = true;
                                    }
                                }
                            }
                            engine.IndexMany(titles, scan.StartSeq);
                            if (scan.BatchPosition == scan.Batch.Length) { scan.Batch = null; scan.BatchPosition = 0; }
                        }
                        if (scan.Position == scan.Candidates.Length)
                        {
                            var current = journal.State.Libraries[scan.Library.DirectoryKey];
                            if (!scan.Library.BaselineComplete)
                            {
                                lock (coverageGate)
                                {
                                    var baseline = baselines[scan.Library.Id];
                                    current = current with { Locations = baseline.Locations };
                                    baseline.VerifiedEpoch = scan.Epoch;
                                    var worker = lanes.RunningRefresh;
                                    if (worker != null || scan.ImportVersion != baseline.Version)
                                    {
                                        if (worker == null) reconciliation.Request(scan.Library.Id);
                                        else
                                        {
                                            baseline.Wait = BaselineWait.Running;
                                            baseline.Progress = worker.CurrentProgress ?? 0;
                                        }
                                        scan = null;
                                        throw new LibraryPendingException();
                                    }
                                    if (!baseline.Refreshed)
                                    {
                                        baseline.Wait = BaselineWait.FirstRefresh;
                                        scan = null;
                                        throw new LibraryPendingException();
                                    }
                                    baselines.Remove(scan.Library.Id);
                                    importing.RemoveWhere(r => r.Id == scan.Library.Id);
                                }
                            }
                            journal.Commit(new Change { Kind = "library", Library = current with { BaselineComplete = true, CoveredUntil = now } });
                            if (!TryCover(scan.Library.Id, scan.Epoch)) reconciliation.Request();
                            else failedBaselines.Remove(scan.Library.Id);
                            scan = null;
                            if (inventoryComplete && retryAtInventory.Count == 0 && !lanes.Stuck && error is "libraryStalled" or "jellyfinStalled" or "requiredCallTimeout" or "reconcileFailed" or "inventoryIncomplete" or "channelDropped") SetError("none");
                        }
                    }
                    catch (LibraryPendingException) { }
                    catch (Exception ex) when (engine.LookupFailed(ex))
                    {
                        if (scan is { Library.BaselineComplete: false, Retried: false })
                            retryFirst = scan.Library.Id;
                        else
                        {
                            if (scan is { Library.BaselineComplete: false }) failedBaselines.Add(scan.Library.Id);
                            Uncover(ex is LibraryCallException ? "requiredCallTimeout" : "reconcileFailed", scan?.Library.Id);
                        }
                        scan = null;
                    }
                }
                if (accessGeneration != lanes.Generation)
                {
                    accessGeneration = lanes.Generation;
                    lanes.InvalidateAccess();
                    engine.InvalidateAudienceCursors();
                    lock (coverageGate) checking.Clear();
                    foreach (var priorSchedule in schedules.Values)
                    {
                        priorSchedule.Request = null;
                        priorSchedule.Deferred.Clear();
                    }
                    readyRequested = true;
                }
                if ((Due(readyAt, 30) || readyRequested) && engine.BudgetAvailable())
                {
                    engine.ResetPendingWork();
                    if (Roster() != null)
                    {
                        engine.AdvanceAdds(now, code => { if (code == "requiredCallTimeout") Uncover(code); else SetError(code); });
                        engine.AdvanceRemovals(now, code => { if (code == "requiredCallTimeout") Uncover(code); else SetError(code); });
                    }
                    engine.Sweep(now); readyAt = Mono; readyRequested = rosterPending || engine.WorkPending;
                }
                var coverage = Volatile.Read(ref covered);
                bool allCovered = inventoryComplete && journal.State.Libraries.Values.All(l => coverage.Contains(l.Id) ||
                    baselines.GetValueOrDefault(l.Id)?.Wait == BaselineWait.FirstRefresh);
                bool censusComplete = allCovered && scan is null;
                if (inventoryComplete && audit == null && scan == null && journal.State.Index.Count > 0 &&
                    journal.State.Libraries.Values.Any(l => l.BaselineComplete))
                    audit = new DailyAudit(journal.State, Mono, now);
                if (inventoryComplete && engine.BudgetAvailable() && !lanes.AuditStuck && audit is { } daily)
                {
                    try
                    {
                        if (daily.Advance(lanes, engine, timeProvider, now, diagnostics.Record)) audit = null;
                    }
                    catch (LibraryPendingException) { }
                    catch (Exception ex) when (engine.LookupFailed(ex))
                    { daily.SkipFailedRead(); diagnostics.Record("reconcileFailed"); }
                }
                if (allCovered)
                {
                    uncoveredStamp = null;
                }
                else
                {
                    uncoveredStamp ??= Mono;
                    if (inventoryComplete && retryAtInventory.Count == 0 &&
                        !journal.State.Libraries.Values.Any(l => !coverage.Contains(l.Id) &&
                            (l.BaselineComplete || (l.Id != activeScan?.Library.Id && failedBaselines.Contains(l.Id)))))
                    {
                        if (refreshAdvanced) uncoveredStamp = Mono;
                        if (activeScan != null && baselines.TryGetValue(activeScan.Library.Id, out var baseline) &&
                            activeScan.Progress > baseline.Position)
                        {
                            baseline.Position = activeScan.Progress;
                            uncoveredStamp = Mono;
                        }
                    }
                }
                // Folding happens at send time, respecting backoff. Do not
                // seal between batches, even if the recovery cutoff has passed.
                var folding = journal.State.Notices.Values.Where(n => n.Stage == "outbox" && n.Op == "add" &&
                    n.OutageId == null && (n.Folded || !n.Quiet && (!Rules.Audible(n, now) || n.EnqueuedSeq <= journal.State.Health.QuietThroughSeq)))
                    .Select(n => n.SetupHash).ToHashSet(StringComparer.Ordinal);
                var pendingSetups = pendingSignals.Where(s => s.Op == "add").Select(s => s.Setup).ToHashSet(StringComparer.Ordinal);
                var recoveringSetups = journal.State.Notices.Values.Where(n => n.Stage == "pendingAdd" && (n.Origin == "recovery" || n.Folded || n.EnqueuedSeq <= journal.State.Health.QuietThroughSeq)).Select(n => n.SetupHash).ToHashSet(StringComparer.Ordinal);
                // Freeze only candidates already present when this outage becomes eligible.
                // Later churn cannot extend the finite approval barrier.
                var liveRecoveries = journal.State.Recoveries.Values.Where(r => !r.Emitted).Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
                foreach (string id in recoveryBarriers.Keys.Where(id => !liveRecoveries.Contains(id)).ToArray()) recoveryBarriers.Remove(id);
                foreach (var recovery in journal.State.Recoveries.Values.Where(r => !r.Emitted && r.HasAddition))
                    if (!folding.Contains(recovery.SetupHash) && (censusComplete && !pendingSetups.Contains(recovery.SetupHash) && !recoveringSetups.Contains(recovery.SetupHash)
                        || recovery.Complete || now - recovery.CutoffAt >= 600) && !recoveryBarriers.ContainsKey(recovery.Id))
                        recoveryBarriers[recovery.Id] = (Interlocked.Read(ref bindSequence), recovery.SetupHash,
                            candidates.Values.Where(b => b.SetupHash == recovery.SetupHash).Select(ReportKey).ToHashSet(StringComparer.Ordinal));
                foreach (string hash in schedules.Keys.Where(h => !credentials.ContainsKey(h)).ToArray()) schedules.Remove(hash);
                foreach (var hash in credentials.Keys) if (!schedules.ContainsKey(hash)) schedules[hash] = new();
                while (sentAt.TryPeek(out long prior) && timeProvider.GetElapsedTime(prior) >= TimeSpan.FromMinutes(1)) sentAt.Dequeue();
                while (bindingSentAt.TryPeek(out long bindingAt) && timeProvider.GetElapsedTime(bindingAt) >= TimeSpan.FromMinutes(1)) bindingSentAt.Dequeue();
                foreach (string key in bindWaiters.Keys.ToArray())
                {
                    bindWaiters[key].RemoveAll(w => w.Task.IsCompleted);
                    if (bindWaiters[key].Count == 0) bindWaiters.Remove(key);
                }
                foreach (var b in candidates.Values.ToArray())
                    if (!bindWaiters.ContainsKey(ReportKey(b))) candidates.Remove(b.Key);
                if (Math.Max(Math.Max(reportedBindings.Count, refreshBindings.Count), bindingReportOrder.Count) > journal.State.Bindings.Count + 64)
                {
                    var retainedReports = journal.State.Bindings.Values.Select(ReportKey).ToHashSet(StringComparer.Ordinal);
                    reportedBindings.IntersectWith(retainedReports); refreshBindings.IntersectWith(retainedReports); resolvedBindings.IntersectWith(retainedReports);
                    foreach (string key in bindingReportOrder.Keys.Where(k => !retainedReports.Contains(k)).ToArray()) bindingReportOrder.Remove(key);
                }
                var bindingGroup = journal.State.Bindings.Values.Where(b => !candidates.ContainsKey(b.Key)).Concat(candidates.Values)
                    .Where(b => credentials.ContainsKey(b.SetupHash) && (!reportedBindings.Contains(ReportKey(b)) && !resolvedBindings.Contains(ReportKey(b)) || refreshBindings.Contains(ReportKey(b))))
                    .OrderBy(b => bindingReportOrder.GetValueOrDefault(ReportKey(b))).ThenBy(b => b.Sequence).ThenBy(b => b.Key, StringComparer.Ordinal)
                    .GroupBy(b => b.SetupHash).Where(g => schedules[g.Key].Due(timeProvider)).OrderBy(g => schedules[g.Key].LastAttempt).FirstOrDefault();
                bool eventsWaiting = journal.State.Notices.Values.Any(n => n.Stage == "outbox");
                if (config.RelayOrigin == RelayClient.Origin && bindingGroup is not null && sentAt.Count < 20 && (!eventsWaiting || bindingSentAt.Count < 10) && engine.BudgetAvailable())
                {
                    var report = bindingGroup.Take(64).ToArray();
                    byte[] body = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { v = 3, server = host.SystemId, bindings = report.Select(b => new { registration = b.Registration, profile = b.Profile, userHash = b.UserHash }) });
                    // Before the request starts: a reply can arrive before the next line runs.
                    long reportStarted = Mono;
                    var post = StartPost(config, credentials[bindingGroup.Key], "bindings", body, [], ct);
                    if (post == null) return;
                    sentAt.Enqueue(Mono); bindingSentAt.Enqueue(Mono); schedules[bindingGroup.Key].LastAttempt = Mono;
                    foreach (var b in report) bindingReportOrder[ReportKey(b)] = ++reportOrder;
                    var result = await post;
                    var bindingSchedule = schedules[bindingGroup.Key];
                    if (result.Success) bindingSchedule.Attempts = 0;
                    else bindingSchedule.Delay(timeProvider, ProbeDelay(result, ++bindingSchedule.Attempts, bindingGroup.Key));
                    RecordExchange(bindingGroup.Key, "bindings", result);
                    // Network waiting consumes the HTTP deadline, not the loop's bounded processing budget.
                    slice += Mono - reportStarted;
                    if (result.Success && result.CurrentRegistrations is { } roster)
                    {
                        // Absence from the authenticated roster resolves a stale summary prerequisite
                        // without granting approval or deleting its retained tuple before capacity pressure.
                        foreach (var retained in journal.State.Bindings.Values.Where(b => b.SetupHash == bindingGroup.Key))
                            if (!roster.Contains(Identity.RegistrationRosterKey(retained.SetupHash, retained.Registration))) resolvedBindings.Add(ReportKey(retained));
                    }
                    foreach (var b in report)
                    {
                        if (result.Success)
                        {
                            refreshBindings.Remove(ReportKey(b));
                            if (!result.Accepted.Contains(b.Registration)) resolvedBindings.Add(ReportKey(b));
                        }
                        bool candidate = candidates.Remove(b.Key);
                        var currentConfig = configuration();
                        bool currentSetup = currentConfig.Active && Identity.Hash(currentConfig.Secret) == b.SetupHash;
                        bool accepted = result.Success && result.Accepted.Contains(b.Registration) && currentConfig.Active
                            && (candidate ? currentSetup : Credentials.Available(currentConfig, WallNow).ContainsKey(b.SetupHash));
                        if (candidate && accepted)
                        {
                            var retained = journal.State.Bindings.Values.Where(old => old.SetupHash == b.SetupHash).ToArray();
                            List<Change> changes = [];
                            if (!journal.State.Bindings.ContainsKey(b.Key) && retained.Length >= 500)
                            {
                                var victim = retained.OrderBy(old => result.CurrentRegistrations!.Contains(Identity.RegistrationRosterKey(old.SetupHash, old.Registration)) ? 1 : 0)
                                    .ThenBy(old => old.Sequence).ThenBy(old => old.BoundAt).ThenBy(old => old.Key, StringComparer.Ordinal).First();
                                changes.Add(new() { Kind = "unbinding", Key = victim.Key });
                            }
                            changes.Add(new() { Kind = "binding", Binding = b with { Sequence = journal.State.Seq + 1 } });
                            journal.Commit(changes.ToArray());
                        }
                        if (accepted) { reportedBindings.Add(ReportKey(b)); resolvedBindings.Remove(ReportKey(b)); refreshBindings.Remove(ReportKey(b)); }
                        if (bindWaiters.Remove(ReportKey(b), out var waiters))
                            foreach (var waiter in waiters) waiter.TrySetResult(accepted && currentSetup);
                    }

                }
                foreach (string hash in credentials.Keys)
                {
                    var recovery = journal.State.Recoveries.GetValueOrDefault(hash);
                    bool waiting = recovery is not null && recoveryBarriers.TryGetValue(recovery.Id, out var barrier)
                        && (bindAdmittedThrough < barrier.Through || candidates.Values.Any(b => barrier.Keys.Contains(ReportKey(b))));
                    if (!folding.Contains(hash)) engine.AdvanceRecovery(hash, now, censusComplete && !pendingSetups.Contains(hash) && !recoveringSetups.Contains(hash), waiting);
                }
                // A summary waits for its profile's approvals present at creation. Later registration
                // churn cannot move that finite barrier; legacy events do not depend on bindings.
                var groups = engine.SubmittableNotices().Where(n => n.Stage == "outbox" && (n.Op != "summary" || !journal.State.Recoveries.Values.Any(r => r.Id == n.OutageId && !r.Emitted) &&
                        !journal.State.Bindings.Values.Any(b => b.SetupHash == n.SetupHash && b.Profile == n.Profile && b.Sequence <= n.EnqueuedSeq && !reportedBindings.Contains(ReportKey(b)) && !resolvedBindings.Contains(ReportKey(b)))) &&
                        !Rules.Expired(n, now) && credentials.ContainsKey(n.SetupHash))
                    .GroupBy(n => n.SetupHash).ToArray();
                // Fixed one-second micro-batches start with the first eligible notice per setup.
                // Later signals/readiness cannot slide the deadline; backoff and the shared
                // request limiter still control handoff. The loop awaits every POST serially.
                var readySetups = groups.Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
                foreach (string hash in batchStarted.Keys.Where(hash => !readySetups.Contains(hash)).ToArray())
                {
                    batchStarted.Remove(hash);
                    if (schedules.TryGetValue(hash, out var inactive)) inactive.Request = null;
                    lanes.Live.Forget("send:" + hash);
                    lock (coverageGate) checking.Remove(hash);
                }
                foreach (var readyGroup in groups) batchStarted.TryAdd(readyGroup.Key, Mono);
                var group = groups.Where(g => schedules[g.Key].Due(timeProvider) && Due(batchStarted[g.Key], 1))
                    .OrderBy(g => schedules[g.Key].LastAttempt).FirstOrDefault();
                var pending = group?.OrderBy(n => n.EnqueuedSeq <= journal.State.Health.QuietThroughSeq ? 0 : 1).ThenBy(n => n.QueuedAt).ToArray() ?? [];
                if (config.RelayOrigin == RelayClient.Origin && !tooManyUsers && pending.Length != 0 && engine.BudgetAvailable())
                {
                    var schedule = schedules[group!.Key];
                    while (sentAt.TryPeek(out long sent) && timeProvider.GetElapsedTime(sent) >= TimeSpan.FromMinutes(1)) sentAt.Dequeue();
                    while (eventSentAt.TryPeek(out long sentEvent) && timeProvider.GetElapsedTime(sentEvent) >= TimeSpan.FromMinutes(1)) eventSentAt.Dequeue();
                    // Preserve the binding lane's existing ten-call allowance so frequent
                    // event batches cannot strand approvals past their 15-second deadline.
                    if (sentAt.Count < 20 && eventSentAt.Count < 10)
                    {
                        try
                        {
                            schedule.LastAttempt = Mono;
                            if (PrepareBatch(engine, schedule, pending, group.Key, now) is { } batch &&
                                accessGeneration == lanes.Generation)
                            {
                                var post = StartPost(config, credentials[group.Key], "events", batch.Body, batch.Events.Select(n => n.EventId), ct);
                                if (post == null) return;
                                rosterFailure = null;
                                sentAt.Enqueue(Mono); schedule.LastAttempt = Mono;
                                eventSentAt.Enqueue(Mono);
                                batchStarted.Remove(group.Key);
                                var result = await post;
                                RecordExchange(group.Key, "events", result);
                                if (result.Success)
                                {
                                    if (error == "invalidConfiguration") SetError("none");
                                    engine.Acknowledge(result.Accepted, Now);
                                    schedule.Attempts = 0;
                                    schedule.Delay(timeProvider, TimeSpan.FromSeconds(result.Accepted.Count == batch.Events.Length ? 0 : 30));
                                }
                                else
                                { schedule.Delay(timeProvider, ProbeDelay(result, ++schedule.Attempts, group.Key)); }
                            }
                        }
                        catch (LibraryPendingException) { }
                        catch (LibraryCallException) { schedule.Request = null; Uncover("requiredCallTimeout"); }
                        catch (TooManyUsersException) { schedule.Request = null; SetError("tooManyUsers"); }
                        catch (InvalidDataException) { SetError("invalidConfiguration"); schedule.Delay(timeProvider, TimeSpan.FromMinutes(15)); }
                        catch (Exception ex) when (engine.LookupFailed(ex))
                        { schedule.Request = null; rosterFailure ??= Mono; }
                        finally
                        {
                            if (schedule.Request == null) lock (coverageGate) checking.Remove(group.Key);
                        }
                    }
                }
            }
            if (lanes.Stuck) { SetError(lanes.Stalled ? "jellyfinStalled" : "libraryStalled"); UncoverLibraries(); uncoveredStamp ??= Mono; }
            int outbox = journal.State.Notices.Values.Count(n => n.Stage == "outbox");
            var oldest = journal.State.Notices.Values.Where(n => n.Stage == "outbox" && n.SetupHash == setupHash && !engine.WaitingForAccess(n)).MinBy(n => n.ReadyAt);
            if (oldest == null) { oldestStamp = null; oldestId = null; }
            else
            {
                long age = Math.Clamp(now - oldest.ReadyAt, 0, 86400);
                long observed = Mono - age * timeProvider.TimestampFrequency;
                if (oldestId != oldest.EventId) { oldestStamp = observed; oldestId = oldest.EventId; }
            }
            var evaluationFailure = engine.EvaluationFailure;
            if (error == "itemEvaluationFailed" && !engine.HasEvaluationFailures) SetError("none");
            long? requiredFailure = rosterFailure is long r && evaluationFailure is long e ? Math.Min(r, e) : rosterFailure ?? evaluationFailure;
            var pendingAdd = engine.OldestPendingAlert(Now);
            long? additionStamp = pendingAdd == null ? null : Mono - Math.Clamp(Now - pendingAdd.FirstSeenAt, 0, 86400) * timeProvider.TimestampFrequency;
            string cause = error;
            if (cause is "none" or "itemEvaluationFailed")
                cause = rosterFailure != null ? "adapterUnavailable" : engine.HasEvaluationFailures ? "itemEvaluationFailed" : "none";
            var before = Volatile.Read(ref snapshot);
            Volatile.Write(ref snapshot, before with { SetupHash = setupHash, ProgressStamp = Mono, ErrorCode = cause, RequiredFailureStamp = requiredFailure, OldestAdditionStamp = additionStamp, StorageUnavailable = false, RestartRequired = false, PendingCount = journal.State.Notices.Count - outbox, OutboxDepth = outbox, OldestReadyStamp = oldestStamp, UncoveredStamp = uncoveredStamp,
                Dropped = journal.State.Health.Dropped - journal.State.Health.ReportedDropped, DroppedTotal = journal.State.Health.Dropped, LastAckAt = journal.State.Health.LastAckAt, IndexFull = journal.State.Health.IndexFull, TooManyUsers = tooManyUsers, IndexCount = journal.State.Index.Count, StateBytes = journal.DiskBytes,
                BaselineLibrariesRemaining = journal.State.Libraries.Values.Count(l => !l.BaselineComplete), Bindings = journal.State.Bindings.Values.ToImmutableArray() });
            ObserveHealth(config, CurrentSnapshot());
            journal.MaybeCompact(); healthy();
        }, SetError, ct, (pause, token) => Task.Delay((lanes.Pending || scan is { Candidates: not null, Batch: null } && !lanes.Stuck) && pause == TimeSpan.FromSeconds(1) ? TimeSpan.FromMilliseconds(25) : pause, timeProvider, token));
    }
    public override void Dispose() { base.Dispose(); lanes.Dispose(); diagnostics.Dispose(); }
    internal static TimeSpan ProbeDelay(SendResult result, int attempts, string setup = "") => result.Retryable
        ? Responses.RetryDelay(attempts, result.RetryAfter, Convert.ToUInt16(Identity.Hash(setup + ":" + attempts)[..4], 16) / 65535d)
        : result.RetryAfter is { } hint && hint > TimeSpan.FromMinutes(15) ? hint : TimeSpan.FromMinutes(15);
    private static bool ReconcileInventory(Journal journal, Engine engine, InventoryResult poll, long now, string setup)
    {
        bool changed = false;
        foreach (var removed in poll.Removed)
        {
            changed = true;
            if (journal.State.Notices.Values.Count(n => n.Stage == "outbox") >= State.Capacity)
                engine.EvictOutbox();
            journal.Commit(new Change { Kind = "unlibrary", Key = removed.DirectoryKey },
                new() { Kind = "unroute", Key = removed.Id },
                new() { Kind = "notice", Notice = new()
                {
                    EventId = Identity.EventId(), Op = "rmlibrary", Stage = "outbox", Folders = [removed.Id],
                    At = now, QueuedAt = now, ReadyAt = now, FirstSeenAt = now, Origin = "recovery", Quiet = true, Life = engine.Life(removed.Id) + 1, SetupHash = setup
                } },
                new() { Kind = "remove", Tombstone = new(removed.Id, journal.State.Seq + 1, now, engine.Life(removed.Id) + 1) });
        }
        // Apply shrinking inventories first so intermediate commits also
        // stay inside the serialized library budget.
        foreach (var current in poll.Current.OrderBy(l => l.Locations.Length -
            (journal.State.Libraries.GetValueOrDefault(l.DirectoryKey)?.Locations.Length ?? 0)))
        {
            var old = journal.State.Libraries.GetValueOrDefault(current.DirectoryKey) ??
                journal.State.Libraries.Values.FirstOrDefault(l => !poll.Current.Any(n => n.DirectoryKey == l.DirectoryKey) && l.Locations.Length != 0 && l.Locations.SequenceEqual(current.Locations));
            // During an extension keep the previously covered locations on
            // disk. The open baseline owns the target set until it seals.
            var durable = current;
            if (!current.BaselineComplete && old is { CoveredUntil: > 0 } && old.Id == current.Id)
            {
                var retained = old.Locations.Intersect(current.Locations).ToArray();
                if (retained.Length > 0) durable = current with { Locations = retained, CoveredUntil = old.CoveredUntil };
            }
            if (old is null || old.BaselineComplete != current.BaselineComplete || old.DirectoryKey != current.DirectoryKey || old.Enabled != current.Enabled || !old.Locations.SequenceEqual(durable.Locations) || old.Id != current.Id)
            {
                List<Change> changes = [];
                if (old is not null && old.DirectoryKey != current.DirectoryKey) changes.Add(new() { Kind = "unlibrary", Key = old.DirectoryKey });
                if (old is not null && old.Id != current.Id)
                {
                    // v6 reroute only changes the index. Persist removal routes
                    // explicitly before advancing the library, so replay and a
                    // retry after interruption agree on later bulk membership.
                    var work = journal.State.Notices.Values.Where(n => n.Op is "rm" or "rmbulk" && n.Folders.Contains(old.Id)).ToArray();
                    foreach (var chunk in work.Chunk(100))
                        journal.Commit(chunk.Select(n => new Change { Kind = "notice", Notice = n with
                        {
                            Folders = n.Folders.Select(f => f == old.Id ? current.Id : f).Distinct().Order().ToArray(),
                            Audience = [], At = 0
                        } }).ToArray());
                    changes.Add(new() { Kind = "reroute", Key = old.Id + ":" + current.Id });
                }
                changes.Add(new() { Kind = "library", Library = durable }); journal.Commit(changes.ToArray()); changed = true;
            }
        }
        return changed;
    }
    private sealed class PendingBindingOwner(Dictionary<string, List<TaskCompletionSource<bool>>> waiters) : IDisposable
    {
        public void Dispose()
        {
            foreach (var group in waiters.Values)
                foreach (var waiter in group) waiter.TrySetResult(false);
        }
    }

    private Batch? PrepareBatch(Engine engine, SendSchedule schedule, Notice[] pending, string setup, long now)
    {
        if (schedule.Request == null)
        {
            foreach (var (id, stamp) in schedule.Deferred)
                if (!engine.State.Notices.ContainsKey(id) || timeProvider.GetElapsedTime(stamp) >= TimeSpan.FromSeconds(30))
                    schedule.Deferred.Remove(id);
            List<Notice> candidatesToCheck = [];
            Dictionary<string, Engine.Evidence> evidence = new(StringComparer.Ordinal);
            HashSet<string> deferred = [];
            int start = schedule.Next % pending.Length;
            for (int i = 0; i < Math.Min(pending.Length, Wire.MaxEvents) && engine.BudgetAvailable(); i++)
            {
                int pos = (start + i) % pending.Length;
                schedule.Next = pos + 1;
                if (schedule.Deferred.ContainsKey(pending[pos].EventId)) continue;
                if (engine.Prepare(pending[pos], now) is not { } n) continue;
                if (n.Op == "summary" && !evidence.ContainsKey(n.OutageId!))
                {
                    if (!deferred.Add(n.OutageId!)) continue;
                    try { evidence[n.OutageId!] = engine.SummaryEvidence(n, now); }
                    catch (LibraryPendingException) { continue; }
                    catch (Exception ex) when (ex is not TooManyUsersException && engine.LookupFailed(ex))
                    { schedule.Deferred[n.EventId] = Mono; SetError("itemEvaluationFailed"); continue; }
                }
                candidatesToCheck.Add(n);
            }
            if (candidatesToCheck.Count > 0)
            {
                schedule.Request = new(candidatesToCheck.ToArray(), evidence);
                var ids = candidatesToCheck.Where(n => n.Op == "add").Select(n => n.Id!)
                    .Concat(evidence.Values.SelectMany(proof => proof.Items)).ToHashSet(StringComparer.Ordinal);
                lock (coverageGate) checking[setup] = ids;
            }
        }
        if (schedule.Request is not { } work) return null;
        var checkedBatch = lanes.Handoff(setup, work.Notices, work.Evidence, now);
        schedule.Request = null;
        if (checkedBatch.Decisions.Length < work.Notices.Length)
            schedule.Next = Math.Max(0, Array.FindIndex(pending, n => n.EventId == work.Notices[checkedBatch.Decisions.Length].EventId));
        var users = checkedBatch.Users;
        var positions = users.ToHashSet(StringComparer.Ordinal);
        List<Notice> fresh = [];
        foreach (var decision in checkedBatch.Decisions)
        {
            try
            {
                // A negative over the witnesses alone proves nothing about
                // the remaining titles. Rebuild the incremental proof first.
                if (decision.Notice.Op == "summary" && decision.Failure == null &&
                    work.Evidence[decision.Notice.OutageId!].Expected.Except(decision.Audience).Any()) continue;
                if (engine.ApplyDecision(decision, checkedBatch.At, Now) is not { } evaluated)
                {
                    if (engine.State.Notices.ContainsKey(decision.Notice.EventId)) schedule.Deferred[decision.Notice.EventId] = Mono;
                    continue;
                }
                if (!evaluated.Audience.All(positions.Contains)) { lanes.RefreshTable(); continue; }
                fresh.Add(evaluated);
            }
            catch (Exception ex) when (ex is not TooManyUsersException && engine.LookupFailed(ex))
            { schedule.Deferred[decision.Notice.EventId] = Mono; SetError("itemEvaluationFailed"); }
        }
        // Decisions earlier in the batch may have crossed the audible deadline
        // while other entries retired. Recheck against the actual handoff clock.
        long handoff = Now;
        fresh.RemoveAll(n => !n.Quiet && n.Op != "summary" && !Rules.Audible(n, handoff));
        return Wire.Split(host.SystemId, users, fresh).FirstOrDefault();
    }

    private sealed record HandoffWork(Notice[] Notices, Dictionary<string, Engine.Evidence> Evidence);
    private sealed class SendSchedule
    {
        private long? at;
        private TimeSpan wait;
        public readonly Dictionary<string, long> Deferred = new(StringComparer.Ordinal);
        public int Next;
        public HandoffWork? Request;
        public long LastAttempt { get; set; }
        public int Attempts { get; set; }
        public bool Due(TimeProvider clock) => at is null || clock.GetElapsedTime(at.Value) >= wait;
        public void Delay(TimeProvider clock, TimeSpan delay) { at = clock.GetTimestamp(); wait = delay; }
    }
    // Walk a stable set at a uniform rate over a day. A newer update or
    // removal always wins over an outstanding audit sample.
    private sealed class DailyAudit
    {
        private readonly string[] ids;
        private readonly long began;
        public DailyAudit(State state, long stamp, long now)
        {
            began = stamp;
            // Restart at the current UTC slot so frequent restarts don't
            // continually sample only the first titles.
            var importing = state.Libraries.Values.Where(l => !l.BaselineComplete).Select(l => l.Id).ToHashSet(StringComparer.Ordinal);
            var eligible = importing.Count == 0 ? state.Index.Keys
                : state.Index.Values.Where(t => !t.Folders.Any(importing.Contains)).Select(t => t.Id);
            var ordered = eligible.Order(StringComparer.Ordinal).ToArray();
            int offset = (int)(now % 86400 * ordered.Length / 86400);
            ids = [.. ordered.AsSpan(offset), .. ordered.AsSpan(0, offset)];
        }
        private int position;
        private long? startSeq;
        public void SkipFailedRead()
        {
            // A bad record must not pin the rest of the index.
            position++;
            startSeq = null;
        }
        public bool Advance(LibraryLanes lanes, Engine engine, TimeProvider time, long now, Action<string> record)
        {
            int due = (int)(ids.Length * Math.Min(1, time.GetElapsedTime(began).TotalDays));
            if (position < due)
            {
                startSeq ??= engine.State.Seq;
                var items = lanes.ReadBatch("audit", ids, position, Math.Min(100, due - position), now, audit: true);
                if (items.Any(i => i.Failed)) record("reconcileFailed");
                engine.IndexMany(items.Select(i => i.Item).OfType<ItemSnapshot>().Select(i => i.Title).Where(t => engine.State.Index.ContainsKey(t.Id)), startSeq.Value);
                position += items.Length;
                startSeq = null;
            }
            return position == ids.Length && time.GetElapsedTime(began).TotalDays >= 1;
        }
    }
    private sealed class Scan(Library library, long seq, State state, bool wasCovered, long epoch, long importVersion)
    {
        public long ImportVersion { get; } = importVersion;
        public string PassId { get; } = Identity.EventId();
        public Library Library { get; set; } = library;
        public string[]? Candidates { get; private set; }
        public int MissingStart { get; private set; }
        public bool Retried { get; init; }
        private int indexed;
        public int Progress => indexed + Position;
        public ItemRead[]? Batch { get; set; }
        public int BatchPosition { get; set; }
        public void Compare(IReadOnlyList<Guid> ids, State current)
        {
            var present = ids.Select(id => id.ToString("N")).ToHashSet(StringComparer.Ordinal);
            var candidates = present.Where(id => Library.BaselineComplete ? !Known.Contains(id)
                : !current.Index.TryGetValue(id, out var title) || !title.Folders.Contains(Library.Id)).ToList();
            indexed = present.Count - candidates.Count;
            MissingStart = candidates.Count;
            candidates.AddRange(current.Index.Values.Where(t => t.Folders.Contains(Library.Id) && !present.Contains(t.Id)).Select(t => t.Id));
            Candidates = candidates.ToArray();
        }
        public HashSet<string> Known { get; } = state.DiscoveryKnowledge();
        public long StartSeq { get; } = seq;
        public bool WasCovered { get; } = wasCovered;
        public long Epoch { get; } = epoch;
        public int Position { get; set; }
    }
}
