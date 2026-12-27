using System.Collections.Concurrent;
using System.Collections.Immutable;
using Jellyfin.Plugin.JellySeeNotifications.Core;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.JellySeeNotifications;

internal sealed class LibraryPendingException : Exception;
internal sealed class LibraryCallException : Exception;
internal sealed record ItemSnapshot(Title Title, bool Ready, string? Series);
internal readonly record struct ItemRead(ItemSnapshot? Item, long Finished, bool Failed = false);
internal interface INotificationLibrary
{
    ItemSnapshot? Read(string id, long queuedAt, long now);
    string[] Audience(string? id, string[] folders, long now);
    string[] RecoveryAccess(string id, long now) => Audience(id, [], now);
    long AudienceEvaluatedAt(string id, long now) => now;
    long AudienceEvaluatedAt(string? id, string[] folders, long now) => id is null ? now : AudienceEvaluatedAt(id, now);
    long? EvaluationStamp => null;
    void CancelRead(string id) { }
    void CancelAudience(string? id, string[] folders) { }
    bool ScanRunning { get; }
}
internal sealed class DirectLibrary(IJellyfinCompat compat, string key) : INotificationLibrary
{
    public ItemSnapshot? Read(string id, long queuedAt, long now)
    {
        var item = compat.Get(id);
        return item is null || !compat.IsTitle(item) ? null : new(compat.Describe(item, 0, 0), compat.Ready(item, queuedAt, now), compat.Series(item));
    }
    public string[] Audience(string? id, string[] folders, long now) => compat.Audience(id is null ? null : compat.Get(id), folders, key);
    public bool ScanRunning => false;
}

// Exactly one thread per lane for the process lifetime. A timed-out call retains
// its slot until it really returns; a restart never replaces either lane.
internal sealed class LibraryLane : IDisposable
{
    private readonly BlockingCollection<Action> queue = new(16);
    private readonly Dictionary<string, Request> requests = new(StringComparer.Ordinal);
    private readonly TimeProvider clock;
    private Request? active;
    private int disposed;
    private int completionPulse;
    private sealed class Request(long queued, TimeSpan deadline)
    {
        internal readonly long Queued = queued;
        internal long Started;
        internal readonly TimeSpan Deadline = deadline;
        internal long Finished;
        internal bool Offered;
        internal int TimedOut;
        internal readonly TaskCompletionSource<object?> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    internal LibraryLane(string name, TimeProvider clock)
    {
        this.clock = clock;
        new Thread(() =>
        {
            foreach (var action in queue.GetConsumingEnumerable()) action();
            queue.Dispose();
        }) { IsBackground = true, Name = "JellySee " + name }.Start();
    }
    internal bool Stuck => Volatile.Read(ref active) is { } r && !r.Result.Task.IsCompleted && clock.GetElapsedTime(r.Started) >= r.Deadline;
    internal bool Stalled => Volatile.Read(ref active) is { } r && !r.Result.Task.IsCompleted && clock.GetElapsedTime(r.Started) > TimeSpan.FromMinutes(30);
    internal int Count => requests.Count;
    internal long? LastFinished { get; private set; }
    // Called only by the processing loop. The old physical call retains its lane slot,
    // but its eventual result cannot be adopted by a new request for this key.
    internal void Forget(string key) => requests.Remove(key);
    internal void ForgetAll() => requests.Clear();
    // A slow slice can outlive the sample window. Give each finished read
    // a chance to be collected after a successful roster lookup before aging it out.
    internal void ReleaseUnclaimed()
    {
        foreach (var (key, request) in requests)
        {
            if (!request.Result.Task.IsCompleted) continue;
            if (request.Offered && clock.GetElapsedTime(request.Finished) >= TimeSpan.FromSeconds(20))
                requests.Remove(key);
            else request.Offered = true;
        }
    }
    internal void ForgetOther(string prefix, string keep)
    {
        foreach (string key in requests.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal) && k != keep).ToArray()) requests.Remove(key);
    }
    internal bool Pending => !Stuck && (Interlocked.Exchange(ref completionPulse, 0) != 0 || requests.Values.Any(r => !r.Result.Task.IsCompleted && clock.GetElapsedTime(r.Queued) < TimeSpan.FromMilliseconds(100)));
    internal T Poll<T>(string key, Func<T> call, TimeSpan? deadline = null)
    {
        if (Volatile.Read(ref disposed) != 0) throw new LibraryCallException();
        LastFinished = null;
        if (!requests.TryGetValue(key, out var r))
        {
            if (Stuck) throw new LibraryCallException();
            // Only the physical queue applies backpressure. Retain results across
            // slices for pending notices, outbox entries and the signal drain.
            // At the memory bound recycle a finished result, never a running call.
            if (requests.Count >= 3 * State.Capacity)
            {
                var oldest = requests.Where(pair => pair.Value.Result.Task.IsCompleted).MinBy(pair => pair.Value.Finished);
                requests.Remove(oldest.Key);
            }
            r = new(clock.GetTimestamp(), deadline ?? TimeSpan.FromSeconds(15));
            var request = r;
            Enqueue(request, call);
            requests.Add(key, request);
        }
        if (!r.Result.Task.IsCompleted)
        {
            if (Volatile.Read(ref active) == r && clock.GetElapsedTime(r.Started) >= r.Deadline) { r.TimedOut = 1; throw new LibraryCallException(); }
            throw new LibraryPendingException();
        }
        requests.Remove(key);
        LastFinished = r.Finished;
        if (r.TimedOut != 0 || clock.GetElapsedTime(r.Started, r.Finished) >= r.Deadline) throw new LibraryCallException();
        return (T)r.Result.Task.GetAwaiter().GetResult()!;
    }
    private void Enqueue<T>(Request request, Func<T> call)
    {
        if (!queue.TryAdd(() =>
        {
            request.Started = clock.GetTimestamp();
            Volatile.Write(ref active, request);
            try { var value = call(); request.Finished = clock.GetTimestamp(); Interlocked.Exchange(ref completionPulse, 1); request.Result.TrySetResult(value); }
            catch (Exception ex) { request.Finished = clock.GetTimestamp(); Interlocked.Exchange(ref completionPulse, 1); request.Result.TrySetException(ex); _ = request.Result.Task.Exception; }
            finally { Volatile.Write(ref active, null); }
        })) throw new LibraryPendingException();
    }
    internal async Task<T> CallAsync<T>(Func<T> call, CancellationToken ct)
    {
        if (Volatile.Read(ref disposed) != 0 || Stuck) throw new LibraryCallException();
        var request = new Request(clock.GetTimestamp(), TimeSpan.FromSeconds(15));
        Enqueue(request, call);
        try
        {
            // The heartbeat must still escape a blocked predecessor.
            while (!request.Result.Task.IsCompleted)
            {
                var running = Volatile.Read(ref active);
                var remaining = running == null ? request.Deadline : running.Deadline - clock.GetElapsedTime(running.Started);
                if (remaining <= TimeSpan.Zero && Stuck) throw new LibraryCallException();
                try { await request.Result.Task.WaitAsync(remaining > TimeSpan.Zero ? remaining : request.Deadline, clock, ct); }
                catch (TimeoutException) when (!request.Result.Task.IsCompleted && !Stuck) { }
            }
            var result = await request.Result.Task;
            if (clock.GetElapsedTime(request.Started, request.Finished) >= request.Deadline) throw new LibraryCallException();
            return (T)result!;
        }
        catch (TimeoutException) { throw new LibraryCallException(); }
    }
    public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) != 0) return; queue.CompleteAdding(); }
}

internal sealed class LibraryLanes : INotificationLibrary, IDisposable
{
    private readonly IJellyfinCompat compat;
    private readonly string key;
    private readonly ITaskManager? tasks;
    private readonly TimeProvider clock;
    private long readEpoch, censusEpoch, userGeneration;
    private long libraryGeneration;
    internal (long Users, long Library) Generation => (adapter?.Generation ?? 0, Interlocked.Read(ref libraryGeneration));
    internal void LibraryChanged() => Interlocked.Increment(ref libraryGeneration);
    internal void InvalidateAccess()
    {
        audiences.Clear();
        Live.ForgetOther("audience:", "");
        Live.ForgetOther("send:", "");
    }
    internal void RefreshTable()
    {
        users = null;
        Live.Forget("users");
        refreshTable = true;
    }

    private bool refreshTable;
    internal sealed record Decision(Notice Notice, string[] Audience, bool Gone, Exception? Failure);
    internal sealed record Submission(string[] Users, Decision[] Decisions, long At, (long Users, long Library) Generation);

    // The live worker owns all Jellyfin objects. A single call samples the
    // roster and checks up to one wire batch, including reused folder routes.
    internal Submission Handoff(string setup, Notice[] candidates, Dictionary<string, Engine.Evidence> evidence, long now)
    {
        var generation = Generation;
        long queued = clock.GetTimestamp();
        bool refresh = refreshTable;
        var result = Live.Poll("send:" + setup, () =>
        {
            long began = clock.GetTimestamp();
            string[] table = adapter?.HandoffUsers(key, refresh) ?? compat.Users(key).ToArray();
            long sample = adapter?.SampleTime ?? queued;
            Dictionary<string, string[]> routes = new(StringComparer.Ordinal);
            List<Decision> decisions = [];
            foreach (var n in candidates)
            {
                if (n.Op == "rmlibrary") { decisions.Add(new(n, [], false, null)); continue; }
                try
                {
                    if (n.Op == "summary")
                    {
                        string outage = n.OutageId!;
                        if (!routes.TryGetValue(outage, out var union))
                        {
                            var hashes = new HashSet<string>(StringComparer.Ordinal);
                            foreach (var id in evidence[outage].Items)
                                if (compat.Get(id) is { } title && compat.IsTitle(title))
                                    hashes.UnionWith(adapter?.HandoffAudience(title, [], key) ?? compat.Audience(title, [], key));
                            union = hashes.Order(StringComparer.Ordinal).ToArray();
                            routes.Add(outage, union);
                        }
                        decisions.Add(new(n, union, false, null));
                        continue;
                    }
                    string route = n.Op == "add" ? "id:" + n.Id : "folders:" + string.Join(':', n.Folders);
                    if (!routes.TryGetValue(route, out var audience))
                    {
                        var item = n.Op == "add" ? compat.Get(n.Id!) : null;
                        if (n.Op == "add" && (item == null || !compat.IsTitle(item)))
                        {
                            decisions.Add(new(n, [], true, null));
                            continue;
                        }
                        audience = adapter?.HandoffAudience(item, n.Folders, key) ?? compat.Audience(item, n.Folders, key).ToArray();
                        routes.Add(route, audience);
                    }
                    decisions.Add(new(n, audience, false, null));
                }
                catch (Exception ex) when (ex is not (OutOfMemoryException or TooManyUsersException or LibraryPendingException))
                { decisions.Add(new(n, [], false, ex)); }
                if (clock.GetElapsedTime(began) >= TimeSpan.FromSeconds(1)) break;
            }
            return new Submission(table, decisions.ToArray(), now + (long)Math.Floor(clock.GetElapsedTime(queued, sample).TotalSeconds), generation);
        });
        if (Generation != result.Generation || Rules.Stale(result.At, now)) throw new LibraryPendingException();
        refreshTable = false;
        cachedStamp = null;
        return result;
    }
    private readonly JellyfinCompat? adapter;
    internal readonly LibraryLane Census;
    internal readonly LibraryLane Live;
    // Optional repairs cannot block required membership or live calls.
    private readonly LibraryLane repairs;
    internal bool AuditStuck => repairs.Stuck;
    // Only the processing loop accesses these bounded, short-lived immutable results.
    // Completion time belongs to the worker, even when the loop collects a result much later.
    private long? cachedStamp;
    public long? EvaluationStamp => cachedStamp ?? Live.LastFinished;
    private readonly Dictionary<string, (long At, long Finished, ItemSnapshot? Item)> items = new(StringComparer.Ordinal);
    private (long At, long? Slice, string[] Values)? users;
    private readonly Dictionary<string, (long At, long Finished, long EvaluatedAt, string[] Audience)> audiences = new(StringComparer.Ordinal);
    internal LibraryLanes(IJellyfinCompat compat, string key, TimeProvider clock, ITaskManager? tasks = null)
    {
        this.compat = compat; this.key = key; this.clock = clock; this.tasks = tasks;
        adapter = compat as JellyfinCompat;
        adapter?.StartRoster(clock);
        Census = new("census", clock); Live = new("live items", clock); repairs = new("daily audit", clock);
    }
    internal IScheduledTaskWorker? Refresh => tasks?.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask.Key == "RefreshLibrary");
    internal IScheduledTaskWorker? RunningRefresh => Refresh is { State: not TaskState.Idle } worker ? worker : null;
    public bool ScanRunning => RunningRefresh != null;
    internal bool Stuck => Census.Stuck || Live.Stuck;
    internal bool Pending => Census.Pending || Live.Pending;
    internal bool Stalled => Census.Stalled || Live.Stalled;
    internal (InventoryView View, TaskResult? Result) Inventory(bool checkCompletion = false) =>
        Census.Poll("inventory:" + censusEpoch, () =>
        {
            var view = compat.ReadInventory();
            // Jellyfin may read task history from disk on first access.
            var result = checkCompletion && Refresh is { State: TaskState.Idle } worker ? worker.LastExecutionResult : null;
            return (new InventoryView(view.Libraries.Select(l => l with { Locations = l.Locations.ToArray() }).ToArray(), view.Roots.ToArray()), result);
        });
    internal IReadOnlyList<Guid> Ids(string folder, string pass = "")
    {
        string request = "ids:" + folder + ":" + censusEpoch + ":" + pass;
        // NotificationService owns one census pass at a time. A new pass cancels abandoned results.
        Census.ForgetOther("ids:", request);
        return Census.Poll(request, () => compat.Ids(folder).ToImmutableArray(), TimeSpan.FromSeconds(120));
    }
    private void CheckRoster()
    {
        if (adapter is null || userGeneration == adapter.Generation) return;
        userGeneration = adapter.Generation;
        users = null;
        audiences.Clear();
        Live.Forget("users");
        Live.ForgetOther("audience:", "");
    }
    internal string[] Users() => Users(null);
    internal string[] Users(long? slice)
    {
        CheckRoster();
        // An asynchronous result belongs to the slice that collects it. Its
        // original timestamp limits reuse across subsequent slices.
        if (users is { } cached && (slice.HasValue && slice == cached.Slice ||
            clock.GetElapsedTime(cached.At) < TimeSpan.FromSeconds(20))) return cached.Values;
        var sample = Live.Poll("users", () => (Values: compat.Users(key).ToArray(), At: adapter?.SampleTime ?? clock.GetTimestamp()));
        if (adapter != null && userGeneration != adapter.Generation)
            throw new LibraryPendingException();
        Live.ReleaseUnclaimed();
        users = (sample.At, slice, sample.Values);
        return sample.Values;
    }
    internal Task<AdminSnapshot> Admins(CancellationToken ct)
    {
        long queued = clock.GetTimestamp();
        return Live.CallAsync(() =>
        {
            var hashes = adapter?.AdminUserHashes(key, queued) ?? compat.AdminUserHashes(key);
            return new AdminSnapshot(hashes.ToImmutableArray(), adapter?.SampleTime ?? clock.GetTimestamp());
        }, ct);
    }
    internal void NewSession() { adapter?.ResetRoster(); censusEpoch++; readEpoch++; Census.ForgetAll(); Live.ForgetAll(); repairs.ForgetAll(); items.Clear(); audiences.Clear(); users = null; }
    public ItemSnapshot? Read(string id, long queuedAt, long now)
    {
        if (items.TryGetValue(id, out var cached) && clock.GetElapsedTime(cached.At) < TimeSpan.FromSeconds(20))
        { cachedStamp = cached.Finished; return cached.Item; }
        cachedStamp = null;
        var result = Live.Poll("item:" + id + ":" + readEpoch, () => Describe(id, now));
        Remember(id, new(result, Live.LastFinished!.Value));
        return result;
    }
    private ItemSnapshot? Describe(string id, long now)
    {
        var item = compat.Get(id);
        if (item is null || !compat.IsTitle(item)) return null;
        var t = compat.Describe(item, 0, 0);
        return new(t with { Folders = t.Folders.ToArray() }, compat.Ready(item, now, now), compat.Series(item));
    }
    internal void Remember(string id, ItemRead read)
    {
        if (items.Count >= 2048) items.Remove(items.MinBy(p => p.Value.At).Key);
        items[id] = (clock.GetTimestamp(), read.Finished, read.Item);
    }
    // Census batches never occupy the live queue. Yield early on slow storage.
    internal ItemRead[] ReadBatch(string pass, string[] ids, int start, int count, long now, bool audit = false)
    {
        string request = "batch:" + pass + ":" + start;
        var lane = audit ? repairs : Census;
        lane.ForgetOther("batch:", request);
        return lane.Poll(request, () =>
        {
            long began = clock.GetTimestamp();
            List<ItemRead> results = new(count);
            for (int i = start; i < start + count; i++)
            {
                // A later title can hold the batch open across newer live failures.
                try { results.Add(new(Describe(ids[i], now), clock.GetTimestamp())); }
                catch (Exception ex) when (audit && ex is not OutOfMemoryException)
                { results.Add(new(null, clock.GetTimestamp(), Failed: true)); }
                if (clock.GetElapsedTime(began) >= TimeSpan.FromSeconds(1)) break;
            }
            return results.ToArray();
        });
    }
    internal void Invalidate(string id)
    {
        items.Remove(id); audiences.Remove("id:" + id);
        CancelRead(id); CancelAudience(id, []);
    }
    public void CancelRead(string id) => Live.Forget("item:" + id + ":" + readEpoch);
    public void CancelAudience(string? id, string[] folders)
    {
        string route = id is not null ? "id:" + id : "folders:" + string.Join(':', folders);
        Live.Forget("audience:" + route + ":" + readEpoch);
    }
    public string[] RecoveryAccess(string id, long now)
    {
        // The cursor retains progress within a submission. Do not carry an
        // earlier attempt's negative (or positive) result into another one.
        audiences.Remove("id:" + id);
        return Audience(id, [], now);
    }
    private long? sliceStart;
    internal void BeginSlice(long start) => sliceStart = start;
    public string[] Audience(string? id, string[] folders, long now)
    {
        string route = id is not null ? "id:" + id : "folders:" + string.Join(':', folders);
        CheckRoster();
        if (audiences.TryGetValue(route, out var cached) && clock.GetElapsedTime(cached.At) < (cached.Audience.Length == 0 ? TimeSpan.FromSeconds(25) : TimeSpan.FromMinutes(20)) && !Rules.Stale(cached.EvaluatedAt, now))
        { cachedStamp = cached.Finished; return cached.Audience; }
        cachedStamp = null;
        long queued = clock.GetTimestamp();
        long slice = sliceStart ?? queued;
        var result = Live.Poll("audience:" + route + ":" + readEpoch, () =>
        {
            var item = id is null ? null : compat.Get(id);
            string[] usersNow = id is not null && (item is null || !compat.IsTitle(item)) ? [] :
                adapter?.Audience(item, folders, key, slice) ?? compat.Audience(item, folders, key).ToArray();
            long at = adapter != null && usersNow.Length > 0 ? adapter.SampleTime : clock.GetTimestamp();
            return (Users: usersNow, At: now + (long)Math.Floor(clock.GetElapsedTime(queued, at).TotalSeconds));
        });
        if (Rules.Stale(result.At, now) || adapter != null && userGeneration != adapter.Generation) throw new LibraryPendingException();
        if (audiences.Count >= 2048) audiences.Remove(audiences.MinBy(p => p.Value.At).Key);
        audiences[route] = (clock.GetTimestamp(), Live.LastFinished!.Value, result.At, result.Users); return result.Users;
    }
    public long AudienceEvaluatedAt(string id, long now) => AudienceEvaluatedAt(id, [], now);
    public long AudienceEvaluatedAt(string? id, string[] folders, long now)
    {
        string route = id is not null ? "id:" + id : "folders:" + string.Join(':', folders);
        return audiences.TryGetValue(route, out var sample) ? sample.EvaluatedAt : now;
    }
    private int disposed;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        adapter?.StopRoster(); Census.Dispose(); Live.Dispose(); repairs.Dispose();
    }
}
