using Jellyfin.Plugin.JellySeeNotifications.Core;
using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.JellySeeNotifications;

// Called exclusively by NotificationService's one loop. No locks, tasks, timers or network here.
public sealed class Engine
{
    private readonly Journal journal;
    private readonly INotificationLibrary source;
    private readonly string serverKey;
    public Engine(Journal journal, IJellyfinCompat compat, string serverKey) : this(journal, new DirectLibrary(compat, serverKey), serverKey) { }
    internal Engine(Journal journal, INotificationLibrary source, string serverKey, TimeProvider? clock = null, CancellationToken stopping = default) { this.stopping = stopping; this.clock = clock ?? TimeProvider.System; this.journal = journal; this.source = source; this.serverKey = serverKey; }
    internal Func<bool> BudgetAvailable { get; set; } = () => true;
    internal bool WorkPending { get; private set; }
    internal void ResetPendingWork() => WorkPending = false;
    private readonly Dictionary<string, AudienceCursor> summaryAudiences = new(StringComparer.Ordinal);
    private sealed class AudienceCursor(string[] items)
    {
        internal string[] Items = items;
        internal int Next;
        internal readonly Queue<string> Pending = new();
        internal readonly Dictionary<string, (string Item, long At)> Proofs = new(StringComparer.Ordinal);
    }
    public State State => journal.State;
    // Only a completed decision can excuse an overdue addition. An asynchronous
    // retry leaves that decision in force until its result is available.
    private readonly HashSet<string> emptyOutbox = new(StringComparer.Ordinal);
    internal bool WaitingForAccess(Notice n) => emptyOutbox.Contains(n.EventId);
    private readonly HashSet<string> waitingAdds = new(StringComparer.Ordinal);
    internal string? CurrentSetup { get; set; }
    internal Notice? OldestPendingAlert(long now) => State.Notices.Values
        .Where(n => n.Stage == "pendingAdd" && (CurrentSetup == null || CurrentSetup == n.SetupHash) && n.EnqueuedSeq > State.Health.QuietThroughSeq &&
            Rules.Audible(n, now) && !waitingAdds.Contains(n.EventId)).MinBy(n => n.FirstSeenAt);

    private readonly TimeProvider clock;
    private readonly CancellationToken stopping;
    internal bool LookupFailed(Exception ex) => ex is not (StatePersistenceException or OutOfMemoryException)
        && (ex is not OperationCanceledException || !stopping.IsCancellationRequested);

    private readonly FailureStreak failedReads = new();
    private readonly FailureStreak failedAudiences = new();
    private sealed class FailureStreak
    {
        private readonly Dictionary<(string EventId, string Target), long> failures = new();
        private long lastSuccess = long.MinValue;
        internal bool Any => failures.Count != 0;

        internal void Failed(string eventId, string target, long stamp)
        {
            if (stamp >= lastSuccess) failures.TryAdd((eventId, target), stamp);
        }

        internal void Succeeded(long stamp, string? onlyEvent)
        {
            // A cached or late-collected sample cannot end a newer failure.
            if (stamp <= lastSuccess) return;
            // Rechecking a known empty audience can resolve its own error,
            // but does not prove that other failing alerts can leave.
            if (onlyEvent == null) lastSuccess = stamp;
            foreach (var (id, since) in failures)
                if (since < stamp && (onlyEvent == null || onlyEvent == id.EventId)) failures.Remove(id);
        }

        internal long? Since(State state, string? setup)
        {
            // A restored addition and its quiet repair retire separately but check the same title.
            string? first = null;
            bool distinct = false;
            foreach (var key in failures.Keys)
            {
                if (!state.Notices.TryGetValue(key.EventId, out var n) || setup != null && n.SetupHash != setup) { failures.Remove(key); continue; }
                first ??= key.Target;
                if (key.Target != first) distinct = true;
            }
            return distinct ? failures.Values.Min() : null;
        }
    }
    internal bool HasEvaluationFailures => failedReads.Any || failedAudiences.Any;
    internal long? EvaluationFailure
    {
        get
        {
            long? reads = failedReads.Since(State, CurrentSetup), audiences = failedAudiences.Since(State, CurrentSetup);
            return reads is long r && audiences is long a ? Math.Min(r, a) : reads ?? audiences;
        }
    }
    private T Evaluate<T>(Notice notice, FailureStreak failures, Func<T> read, string? bulkFolder = null)
    {
        try
        {
            T result = read();
            if (CurrentSetup == null || CurrentSetup == notice.SetupHash) failures.Succeeded(source.EvaluationStamp ?? clock.GetTimestamp(),
                result is string[] { Length: 0 } ? notice.EventId : null);
            return result;
        }
        catch (Exception ex) when (ex is not (LibraryPendingException or TooManyUsersException) && LookupFailed(ex))
        {
            string target = notice.Op == "add" ? notice.Id! : notice.Op == "rm" ? notice.EventId : "folders:" + (bulkFolder ?? string.Join(':', notice.Folders));
            if (CurrentSetup == null || CurrentSetup == notice.SetupHash) failures.Failed(notice.EventId, target, source.EvaluationStamp ?? clock.GetTimestamp());
            throw;
        }
    }
    private bool sweepEvidence = true;
    private void CancelNotice(string eventId)
    {
        waitingAdds.Remove(eventId);
        emptyOutbox.Remove(eventId);
        if (!State.Notices.TryGetValue(eventId, out var n)) return;
        if (n.Op == "summary")
        {
            sweepEvidence = true;
            if (n.OutageId is { } outage && summaryAudiences.Remove(outage, out var cursor))
                foreach (string id in cursor.Pending.Distinct(StringComparer.Ordinal)) source.CancelAudience(id, []);
        }
        else
        {
            if (n.Op == "add") source.CancelRead(n.Id!);
            source.CancelAudience(n.Op == "add" ? n.Id : null, n.Folders);
        }
    }
    private void Retire(string eventId) { CancelNotice(eventId); journal.Commit(new Change { Kind = "retire", Key = eventId }); }
    internal Action<Notice>? AdditionLost { get; set; }
    public void Drop(string eventId, bool loss = true)
    {
        var lost = State.Notices.GetValueOrDefault(eventId);
        CancelNotice(eventId);
        journal.Commit(new Change() { Kind = "retire", Key = eventId }, new() { Kind = "health", Health = State.Health with { Dropped = State.Health.Dropped + 1 } });
        if (loss && lost?.Op == "add") AdditionLost?.Invoke(lost);
    }
    public void Put(Notice notice)
    {
        if (!State.Notices.ContainsKey(notice.EventId)) notice = notice with { EnqueuedSeq = State.Seq + 1 };
        bool outbox = notice.Stage == "outbox";
        if (!State.Notices.ContainsKey(notice.EventId) && State.Notices.Values.Count(n => (n.Stage == "outbox") == outbox) >= State.Capacity)
            Drop(Oldest(outbox).EventId);
        // Moving between queues can also fill the destination.
        else if (State.Notices.TryGetValue(notice.EventId, out var old) && old.Stage != notice.Stage &&
            State.Notices.Values.Count(n => (n.Stage == "outbox") == outbox) >= State.Capacity)
            Drop(Oldest(outbox).EventId);
        journal.Commit(new Change() { Kind = "notice", Notice = notice });
    }
    internal IEnumerable<Notice> SubmittableNotices()
    {
        // Quiet repairs must follow the original's durable acknowledgement (or retirement),
        // even if their metadata became ready first or dictionary/snapshot order changes.
        var first = State.Notices.Values.Where(n => n.Op == "add").GroupBy(n => (n.Id, n.SetupHash))
            .ToDictionary(g => g.Key, g => g.Min(n => n.EnqueuedSeq));
        return State.Notices.Values.Where(n => n.Op != "add" || !n.Quiet || n.EnqueuedSeq <= first[(n.Id, n.SetupHash)]);
    }
    private void PutRestoredAdd(Notice original, Notice hint)
    {
        // Both are pending adds. Publish one transaction so replay sees both or neither.
        string[] protectedIds = [original.EventId, hint.EventId];
        int needed = protectedIds.Count(id => !State.Notices.TryGetValue(id, out var n) || n.Stage == "outbox");
        int excess = Math.Max(0, State.Notices.Values.Count(n => n.Stage != "outbox") + needed - State.Capacity);
        var victims = State.Notices.Values.Where(n => n.Stage != "outbox" && !protectedIds.Contains(n.EventId))
            .OrderBy(n => n.Folded || n.EnqueuedSeq <= State.Health.QuietThroughSeq ? 0 : 1).ThenBy(n => n.QueuedAt).Take(excess).ToArray();
        List<Change> changes = [];
        foreach (var victim in victims) { CancelNotice(victim.EventId); changes.Add(new() { Kind = "retire", Key = victim.EventId }); }
        if (victims.Length != 0) changes.Add(new() { Kind = "health", Health = State.Health with { Dropped = State.Health.Dropped + victims.Length } });
        changes.Add(new() { Kind = "notice", Notice = original });
        changes.Add(new() { Kind = "notice", Notice = hint with { EnqueuedSeq = State.Seq + 1 } });
        journal.Commit(changes.ToArray());
        foreach (var victim in victims)
            if (victim.Op == "add") AdditionLost?.Invoke(victim);
    }
    private bool AdmitCoverage(string[]? folders, out string? id)
    {
        id = folders is null ? null : folders.Length == 0 ? "" : Identity.Hash(string.Concat(folders.Distinct().Order(StringComparer.Ordinal)));
        if (string.IsNullOrEmpty(id) || State.Coverages.ContainsKey(id)) return true;
        var proof = new CoverageProof(id, folders!.Distinct().Order(StringComparer.Ordinal).ToArray());
        if (State.Coverages.Count >= State.Capacity || State.Coverages.Values.Sum(p => p.Folders.Length) + proof.Folders.Length > State.CoverageFolderCapacity)
        {
            var used = State.Notices.Values.Select(n => n.CoverageId).Concat(State.Tombstones.Values.Select(t => t.UnannouncedAdd?.CoverageId)).ToHashSet(StringComparer.Ordinal);
            foreach (var chunk in State.Coverages.Keys.Where(k => !used.Contains(k)).ToArray().Chunk(200))
                journal.Commit(chunk.Select(k => new Change { Kind = "uncoverage", Key = k }).ToArray());
        }
        if (State.Coverages.Count >= State.Capacity || State.Coverages.Values.Sum(p => p.Folders.Length) + proof.Folders.Length > State.CoverageFolderCapacity)
        {
            // Empty proof means no live authority. Work and same-ID holds still reach the journal.
            id = "";
            journal.Commit(new Change { Kind = "health", Health = State.Health with { Dropped = State.Health.Dropped + 1 } }); return false;
        }
        journal.Commit(new Change { Kind = "coverage", Coverage = proof }); return true;
    }
    public int Life(string id) => Math.Max(State.Lifecycles.GetValueOrDefault(id), State.Index.TryGetValue(id, out var title) ? title.Life : 0);
    // Keep the v6 bulk replay predicate unchanged. A pending removal can
    // still be cancelled after that window if a scan held it longer.
    private static bool Restoring(Notice removal, ILookup<(string? Id, string Setup), Notice> pending) =>
        removal.Stage == "pendingRemove" && pending[(removal.Id, removal.SetupHash)].Any(a => a.QueuedAt >= removal.QueuedAt);
    internal Notice? HeldRemoval(string id, string setup)
    {
        var pending = Rules.PendingReadds(State.Notices.Values, State.Index);
        return State.Notices.Values.FirstOrDefault(n => n.Op == "rm" && n.Id == id && n.SetupHash == setup && Restoring(n, pending));
    }
    // False requests reconciliation after receipt authority was reduced. Work is already durable.
    public bool QueueAdd(string id, string type, string eventId, long now, string setup, string origin = "live", bool folded = false, string[]? receiptCoverage = null)
    {
        if (State.Notices.Values.Any(n => n.Op == "add" && n.Id == id && n.Life == Life(id))) return true;
        bool authorityRetained = AdmitCoverage(receiptCoverage, out string? coverageId);
        // Jellyfin IDs derive from type + path. A same-ID callback is the same file,
        // even if scan churn changed the provider metadata or advanced its lifecycle.
        State.Tombstones.TryGetValue(id, out var tomb);
        bool indexed = State.Index.ContainsKey(id);
        bool readd = indexed || tomb is not null && now - tomb.At < 86400 ||
            State.Additions.TryGetValue(id, out var addition) && now - addition.At < 86400;
        // Preserve the original, still-unacknowledged live add; this is its retry, not a new
        // re-add announcement. Keeping e also lets the relay deduplicate a lost acknowledgement.
        var owed = !indexed && tomb is not null && now - tomb.At < 86400 && tomb.UnannouncedAdd?.SetupHash == setup ? tomb.UnannouncedAdd : null;
        var notice = new Notice { EventId = owed?.EventId ?? eventId, Id = id, Type = type, QueuedAt = now, Life = Life(id), SetupHash = setup, Origin = owed is null ? origin : "live", FirstSeenAt = owed?.FirstSeenAt ?? now, Quiet = folded || owed is null && readd, Folded = folded && (owed is not null || !readd), OutageId = owed?.OutageId, EnqueuedSeq = owed?.EnqueuedSeq ?? 0, CoverageId = owed is null ? coverageId : owed.CoverageId };
        if (owed is null) Put(notice);
        else
            // Always repair membership separately: callback receipt time cannot prove whether
            // a removal drained while its metadata read was pending. The original retry stays idempotent.
            PutRestoredAdd(notice, notice with { EventId = eventId == notice.EventId ? Identity.EventId() : eventId, Life = Life(id), Origin = origin, FirstSeenAt = now, Quiet = true, Folded = false, OutageId = null, CoverageId = coverageId });
        return authorityRetained;
    }
    public void Index(BaseItem item, long passSeq = long.MaxValue)
    {
        if (source.Read(item.Id.ToString("N"), 0, 0) is { } snapshot) Index(snapshot.Title, passSeq);
    }
    internal void Index(Title title, long passSeq = long.MaxValue) => IndexMany([title], passSeq);
    internal void IndexMany(IEnumerable<Title> titles, long passSeq)
    {
        List<Change> batch = [];
        int remaining = State.IndexCapacity - State.Index.Count;
        bool full = State.Health.IndexFull;
        foreach (var title in titles)
        {
            if (State.Tombstones.TryGetValue(title.Id, out var dead) && dead.Seq > passSeq) continue;
            if (State.Index.TryGetValue(title.Id, out var existing))
            {
                if (existing.Seq > passSeq || existing.Type == title.Type && existing.ProviderDigest == title.ProviderDigest &&
                    existing.Folders.SequenceEqual(title.Folders)) continue;
            }
            else if (remaining-- <= 0)
            {
                if (!full) batch.Add(new() { Kind = "health", Health = State.Health with { IndexFull = true } });
                full = true;
                continue;
            }
            batch.Add(new() { Kind = "title", Title = title with { Seq = State.Seq + 1, Life = Life(title.Id) } });
            if (batch.Count >= 100) { journal.Commit(batch.ToArray()); batch.Clear(); }
        }
        if (batch.Count != 0) journal.Commit(batch.ToArray());
    }
    public void Remove(string id, string eventId, long now, string setup, string origin = "live", bool quiet = false)
    {
        // Duplicate descendant/root-reconcile removals do not advance a lifecycle twice.
        bool indexed = State.Index.TryGetValue(id, out var title);
        var observed = HeldRemoval(id, setup);
        if (title is null && State.Tombstones.ContainsKey(id) && observed is null && !State.Notices.Values.Any(n => n.Id == id && n.Op == "add" && n.Life == Life(id))) return;
        // A final delete can supersede a re-add whose first metadata read never completed.
        if (title is null && observed is not null) title = new(id, observed.Type!, observed.Folders, observed.ProviderDigest, State.Seq, Life(id));
        int life = checked(Life(id) + 1);
        if (State.Tombstones.Count >= State.IndexCapacity && !State.Tombstones.ContainsKey(id))
            journal.Commit(new Change() { Kind = "untombstone", Key = State.Tombstones.Values.MinBy(t => t.At)!.Id });
        var original = State.Notices.Values.FirstOrDefault(n => n.Id == id && n.Op == "add" && n.SetupHash == setup && n.Origin == "live" && !n.Quiet && !n.Folded);
        var obligation = original is not null ? new AddObligation(original.EventId, original.FirstSeenAt, original.SetupHash, original.OutageId, original.EnqueuedSeq, original.CoverageId) :
            !indexed && State.Tombstones.TryGetValue(id, out var previous) && now - previous.At < 86400 && previous.UnannouncedAdd?.SetupHash == setup ? previous.UnannouncedAdd : null;
        var tomb = new Tombstone(id, State.Seq + 1, now, life, obligation);
        Notice? removal = title is null ? null : new()
        {
            EventId = eventId, Op = "rm", Stage = "pendingRemove", Id = id, Type = title.Type,
            Folders = title.Folders, ProviderDigest = title.ProviderDigest, Life = life, QueuedAt = now, SetupHash = setup, Origin = origin, FirstSeenAt = now, Quiet = quiet, EnqueuedSeq = State.Seq + 1
        };
        if (removal is not null && State.Notices.Values.Count(n => n.Stage != "outbox") >= State.Capacity)
            Drop(Oldest(false).EventId);
        List<Change> changes = [new() { Kind = "remove", Tombstone = tomb }];
        if (State.Additions.TryGetValue(id, out var departed) && departed.ProviderDigest != null)
            changes.Add(new() { Kind = "addition", Addition = departed with { ProviderDigest = null } });
        if (removal is not null) changes.Add(new() { Kind = "notice", Notice = removal });
        var pendingReadds = Rules.PendingReadds(State.Notices.Values, State.Index);
        foreach (var prior in State.Notices.Values.Where(n => n.Id == id && n.Op == "rm" && n.SetupHash == setup && Restoring(n, pendingReadds)).ToArray())
        { CancelNotice(prior.EventId); changes.Add(new() { Kind = "retire", Key = prior.EventId }); }
        foreach (var pending in State.Notices.Values.Where(n => n.Id == id && n.Op == "add" && n.Life < life).ToArray())
        { CancelNotice(pending.EventId); changes.Add(new() { Kind = "retire", Key = pending.EventId }); }
        // Tombstone, occurrence and retirement of the old pending addition are one durable transition.
        journal.Commit(changes.ToArray());
    }
    // Consume the two matching fingerprints in the same transaction as the quiet decisions.
    // The indexed title keeps its digest for a later, independent deletion.
    private Notice Pair(Notice removal, Notice n, Addition fingerprint)
    {
        n = n with { Quiet = true, Folded = false, ProviderDigest = fingerprint.ProviderDigest, Folders = fingerprint.Folders };
        List<Change> quietChanges = [new() { Kind = "notice", Notice = removal with { Quiet = true, ProviderDigest = null } }, new() { Kind = "notice", Notice = n }];
        // Metadata may acquire its digest after discovery. Retract this occurrence's provisional
        // recovery candidate when it becomes a proven move, before any summary is emitted.
        if (n.OutageId is not null && State.Recoveries.TryGetValue(n.SetupHash, out var recovery) && recovery.Id == n.OutageId && !recovery.Emitted &&
            State.RecoveryItems.TryGetValue(n.OutageId + ":" + n.Id, out var candidate) && candidate.EventId == n.EventId)
        {
            quietChanges.Add(new() { Kind = "unrecoveryItem", Key = candidate.Key });
            quietChanges.Add(new() { Kind = "recovery", Recovery = recovery with { HasAddition = State.RecoveryItems.Values.Any(r => r.OutageId == recovery.Id && r.Key != candidate.Key) } });
        }
        if (State.Additions.TryGetValue(fingerprint.Id, out var history) && history.At == fingerprint.At && history.SetupHash == fingerprint.SetupHash)
            quietChanges.Add(new() { Kind = "addition", Addition = history with { ProviderDigest = null } });
        journal.Commit(quietChanges.ToArray());
        return n;
    }

    private int nextAdd;
    public void AdvanceAdds(long now, Action<string> error, string? onlyId = null)
    {
        var adds = State.Notices.Values.Where(n => n.Stage == "pendingAdd" && (onlyId == null || n.Id == onlyId))
            .OrderBy(n => n.EnqueuedSeq).ThenBy(n => n.EventId, StringComparer.Ordinal).ToArray();
        for (int i = 0; i < adds.Length; i++)
        {
            if (!BudgetAvailable()) { WorkPending = true; break; }
            int position = onlyId == null ? nextAdd % adds.Length : i;
            if (onlyId == null) nextAdd = (position + 1) % adds.Length;
            var n = ClockSafe(adds[position]);
            bool wasWaiting = waitingAdds.Remove(n.EventId);
            try
            {
                var item = Evaluate(n, failedReads, () => source.Read(n.Id!, n.FirstSeenAt, now));
                if (item is null) { Retire(n.EventId); continue; }
                // Fingerprint a discovered replacement before readiness can delay it.
                var description = item.Title;
                if (n.ProviderDigest != description.ProviderDigest || !n.Folders.SequenceEqual(description.Folders))
                { n = n with { ProviderDigest = description.ProviderDigest, Folders = description.Folders }; Put(n); }
                if (!State.Additions.ContainsKey(n.Id!) && State.Additions.Count >= State.Capacity)
                    journal.Commit(new Change() { Kind = "unaddition", Key = State.Additions.Values.MinBy(a => a.At)!.Id });
                // Discovery time is the occurrence time, even when metadata took minutes.
                var fingerprint = new Addition(n.Id!, description.Type, description.Folders, n.Quiet && !n.Folded ? null : description.ProviderDigest, n.EnqueuedSeq <= State.Health.QuietThroughSeq ? n.QueuedAt : n.FirstSeenAt, n.SetupHash);
                if (!State.Additions.TryGetValue(n.Id!, out var previous) || previous.At != fingerprint.At || previous.SetupHash != fingerprint.SetupHash ||
                    previous.Type != fingerprint.Type || previous.ProviderDigest != fingerprint.ProviderDigest || !previous.Folders.SequenceEqual(fingerprint.Folders))
                    journal.Commit(new Change() { Kind = "addition", Addition = fingerprint });
                var removal = fingerprint.ProviderDigest == null ? null : State.Notices.Values
                    .Where(r => r.Op == "rm" && Rules.Upgrade(r, fingerprint)).MinBy(r => r.EnqueuedSeq);
                bool quiet = n.Quiet || removal is not null;
                if (removal is not null)
                {
                    n = Pair(removal, n, fingerprint);
                }
                bool duplicate = State.HasOtherEdition(description);
                if (!n.Folded && !quiet && duplicate && n.HoldUntil == 0)
                { Put(n with { HoldUntil = n.FirstSeenAt + 1800, HoldForScan = source.ScanRunning }); waitingAdds.Add(n.EventId); continue; }
                if (!n.Folded && !quiet && n.HoldUntil != 0 && (n.HoldForScan ? source.ScanRunning && now < n.HoldUntil : now < n.FirstSeenAt + Rules.MoveWindow))
                { waitingAdds.Add(n.EventId); continue; }
                // Coverage can reduce receipt authority only after a possible move resolves.
                // Preserve origin/time; fold an uncovered live original into ordinary recovery.
                bool uncovered = n.CoverageId is { } proof && (description.Folders.Length == 0 || (proof.Length == 0 || !description.Folders.All(State.Coverages[proof].Folders.Contains)));
                if (uncovered && n.Origin == "live" && !quiet && !n.Folded)
                { n = n with { Quiet = true, Folded = true }; Put(n); quiet = true; }
                if ((!quiet || n.Folded) && !Rules.Audible(n, now))
                { RecoverAddition(n, now); n = State.Notices[n.EventId]; }
                // A proven same-file re-add needs no new-title metadata delay. Index it and
                // cancel the removal while it is still held.
                bool sameFile = State.Tombstones.TryGetValue(n.Id!, out var dead) && n.QueuedAt - dead.At < 86400 &&
                    (n.Quiet || dead.UnannouncedAdd?.EventId == n.EventId) || n.Quiet && State.Index.ContainsKey(n.Id!);
                if (!item.Ready && !n.Folded && !sameFile && now - n.FirstSeenAt < 900) continue;
                Index(description);
                // Keep removal metadata until the replacement is actually indexed: a second remove
                // while metadata is pending must still have a removal to deliver.
                if (State.Index.ContainsKey(n.Id!))
                    foreach (var held in State.Notices.Values.Where(r => r.Op == "rm" && r.Stage == "pendingRemove" && r.Id == n.Id && r.SetupHash == n.SetupHash && n.QueuedAt >= r.QueuedAt).ToArray())
                    {
                        var departed = held.Folders.Except(description.Folders).ToArray();
                        if (departed.Length == 0) Retire(held.EventId);
                        else Put(held with { Folders = departed, Quiet = true });
                    }
                var audience = Evaluate(n, failedAudiences, () => source.Audience(n.Id, description.Folders, now));
                if (audience.Length == 0)
                {
                    if (Rules.AudienceExpired(n, now)) Drop(n.EventId, loss: false);
                    else waitingAdds.Add(n.EventId);
                    continue;
                }
                Put(n with { Stage = "outbox", ReadyAt = now, Folders = description.Folders, ProviderDigest = description.ProviderDigest, Series = item.Series, Audience = audience, At = source.AudienceEvaluatedAt(n.Id, description.Folders, now), Quiet = quiet });
            }
            catch (LibraryPendingException)
            {
                if (wasWaiting) waitingAdds.Add(n.EventId);
                WorkPending = true;
            }
            catch (LibraryCallException) { error("requiredCallTimeout"); }
            catch (TooManyUsersException) { error("tooManyUsers"); return; }
            catch (Exception ex) when (LookupFailed(ex)) { error("itemEvaluationFailed"); }
        }
    }
    public void AdvanceRemovals(long now, Action<string> error)
    {
        // Durable pending adds hold only their own removal while metadata resolves.
        var readdHolds = Rules.PendingReadds(State.Notices.Values, State.Index);
        bool AwaitingReadd(Notice removal) => Restoring(removal, readdHolds);
        var pending = State.Notices.Values.Where(n => n.Stage == "pendingRemove" && !AwaitingReadd(n)).OrderBy(n => n.QueuedAt).ToArray();
        if (pending.Length == 0) return;
        var active = State.Notices.Values.Where(n => n.Op == "add").ToLookup(n => (n.Id, n.SetupHash));
        var replacements = State.Additions.Values.Where(a => !active.Contains((a.Id, a.SetupHash)))
            .Concat(active.SelectMany(g => g.Where(n => !n.Quiet || n.Folded)
                .Select(n => new Addition(n.Id!, n.Type!, n.Folders, n.ProviderDigest, n.FirstSeenAt, n.SetupHash))))
            .Where(a => a.ProviderDigest != null).OrderBy(a => a.At).ThenBy(a => a.Id, StringComparer.Ordinal)
            .ToLookup(a => (a.SetupHash, a.Type, a.ProviderDigest));
        HashSet<string> consumed = [];
        foreach (var original in pending)
        {
            if (!BudgetAvailable()) { WorkPending = true; return; }
            var n = ClockSafe(original);
            var match = replacements[(n.SetupHash, n.Type!, n.ProviderDigest)]
                .FirstOrDefault(a => !consumed.Contains(a.Id) && Rules.Upgrade(n, a));
            if (match != null)
            {
                consumed.Add(match.Id);
                var add = active[(match.Id, match.SetupHash)].FirstOrDefault(a => !a.Quiet || a.Folded);
                if (add != null) Pair(n, add, match);
                else journal.Commit(new Change { Kind = "notice", Notice = n with { Quiet = true, ProviderDigest = null } },
                    new() { Kind = "addition", Addition = match with { ProviderDigest = null } });
            }
            else if (!n.Quiet && !Rules.Audible(n, now)) Put(n with { Quiet = true });
        }
        bool scanning = source.ScanRunning;
        // The oldest member may precede the newest by ten minutes.
        // Reserve another five minutes for access checks and delivery.
        bool Held(Notice n) => now - n.QueuedAt < (scanning ? 900 : Rules.MoveWindow);
        HashSet<(string?, string, int)> reserved = [];
        // Keep a whole ten-minute window until every member can be upgrade-checked. This avoids
        // splitting a burst at the exact ten-minute boundary and missing the >200 threshold.
        foreach (var route in State.Notices.Values.Where(n => n.Stage == "pendingRemove").SelectMany(n => n.Folders.Select(f => (Folder: f, Setup: n.SetupHash, n.Origin, n.Quiet))).Distinct().ToArray())
        {
            string folder = route.Folder;
            if (!BudgetAvailable()) { WorkPending = true; return; }
            var candidates = State.Notices.Values.Where(n => n.Stage == "pendingRemove" && !AwaitingReadd(n) && n.SetupHash == route.Setup && n.Origin == route.Origin && n.Quiet == route.Quiet && n.Folders.Contains(folder)).OrderBy(n => n.QueuedAt).ToArray();
            // Skip isolated earlier removals. Reserve every qualifying window even if
            // an audience is pending, so its middle cannot drain as singles.
            for (int i = 0; i + 200 < candidates.Length; i++)
            {
                long start = candidates[i].QueuedAt;
                if (candidates[i + 200].QueuedAt > start + Rules.MoveWindow) continue;
                int end = i + 201;
                while (end < candidates.Length && candidates[end].QueuedAt <= start + Rules.MoveWindow) end++;
                var window = candidates[i..end];
                i = end - 1;
                foreach (var member in window) reserved.Add((member.Id, member.SetupHash, member.Life));
                if (Held(window[^1])) continue;
                // Older readers exclude only restorations within ten minutes.
                // Do not commit an ambiguous bulk until a later read resolves.
                if (State.Notices.Values.Any(n => AwaitingReadd(n) && !Rules.AwaitingReadd(n, readdHolds) &&
                    n.SetupHash == route.Setup && n.Origin == route.Origin && n.Quiet == route.Quiet && n.Folders.Contains(folder) &&
                    n.QueuedAt >= start && n.QueuedAt <= start + Rules.MoveWindow)) continue;
                try
                {
                    var audience = Evaluate(window[0], failedAudiences, () => source.Audience(null, [folder], now), folder);
                    if (audience.Length == 0 && now - start < 1800) continue;
                    Notice bulk = new()
                    {
                        EventId = window[0].EventId, Op = "rmbulk", Stage = "outbox", Folders = [folder], Count = window.Length,
                        QueuedAt = start, ReadyAt = now, EnqueuedSeq = window.Min(n => n.EnqueuedSeq), FirstSeenAt = window.Min(n => n.FirstSeenAt), Origin = route.Origin, Quiet = route.Quiet, At = source.AudienceEvaluatedAt(null, [folder], now), Life = checked(Life(folder) + 1), Audience = audience, SetupHash = window[0].SetupHash
                    };
                    // A compact, deterministic rewrite consumes the complete window atomically.
                    EnsureOutboxSlot();
                    journal.Commit(new Change() { Kind = "bulk", ExcludePendingReadds = true, Notice = bulk, Key = (start + 600).ToString(System.Globalization.CultureInfo.InvariantCulture) }, new() { Kind = "life", Lifecycle = new(folder, bulk.Life) });
                    if (audience.Length == 0) Drop(bulk.EventId);
                }
                catch (LibraryPendingException) { WorkPending = true; }
                catch (LibraryCallException) { error("requiredCallTimeout"); }
                catch (TooManyUsersException) { error("tooManyUsers"); return; }
                catch (Exception ex) when (LookupFailed(ex)) { error("itemEvaluationFailed"); }
            }
        }
        var singles = State.Notices.Values.Where(n => n.Stage == "pendingRemove" && !AwaitingReadd(n) && !Held(n) &&
            !reserved.Contains((n.Id, n.SetupHash, n.Life))).ToArray();
        Dictionary<string, Exception> failedRoutes = new(StringComparer.Ordinal);
        foreach (var n in singles)
        {
            if (!BudgetAvailable()) { WorkPending = true; break; }
            string route = string.Join(':', n.Folders);
            try
            {
                var audience = Evaluate(n, failedAudiences, () => failedRoutes.TryGetValue(route, out var failure) ? throw failure : source.Audience(null, n.Folders, now));
                if (audience.Length == 0) { if (Rules.AudienceExpired(n, now)) Drop(n.EventId, loss: false); continue; }
                Put(n with { Stage = "outbox", ReadyAt = now, Audience = audience, At = source.AudienceEvaluatedAt(null, n.Folders, now) });
            }
            catch (LibraryPendingException) { WorkPending = true; }
            catch (LibraryCallException) { error("requiredCallTimeout"); }
            catch (TooManyUsersException) { error("tooManyUsers"); return; }
            catch (Exception ex) when (LookupFailed(ex)) { failedRoutes[route] = ex; error("itemEvaluationFailed"); }
        }
    }
    private Notice Oldest(bool outbox) => State.Notices.Values.Where(n => (n.Stage == "outbox") == outbox)
        .OrderBy(n => n.Op != "summary" && (n.Folded || n.EnqueuedSeq <= State.Health.QuietThroughSeq) ? 0 : 1).ThenBy(n => n.QueuedAt).First();
    internal void EvictOutbox() => Drop(Oldest(true).EventId);
    private void EnsureOutboxSlot()
    {
        if (State.Notices.Values.Count(n => n.Stage == "outbox") >= State.Capacity)
            EvictOutbox();
    }
    private Notice ClockSafe(Notice n)
    {
        if (n.Op != "summary" && !n.Quiet && n.EnqueuedSeq <= State.Health.QuietThroughSeq)
        { var safe = n with { Quiet = true, Folded = n.Op == "add" }; Put(safe); return safe; }
        return n;
    }
    internal void InvalidateAudienceCursors() => summaryAudiences.Clear();
    internal Notice? Prepare(Notice n, long now)
    {
        if (!State.Notices.TryGetValue(n.EventId, out var current)) return null;
        n = ClockSafe(current);
        if (n.Op == "summary") return n;
        if (n.Op == "add" && n.Folded) { RecoverAddition(n, now); Retire(n.EventId); return null; }
        if (!Rules.Audible(n, now) && !n.Quiet && n.Op == "add")
        {
            RecoverAddition(n, now);
            Retire(n.EventId); return null;
        }
        if (!Rules.Audible(n, now)) n = n with { Quiet = true };
        return n;
    }

    // Standalone refresh and production batch handoff share expiry and folding.
    public Notice? Freshen(Notice n, long now)
    {
        if (Prepare(n, now) is not { } prepared) return null;
        n = prepared;
        if (n.Op == "summary")
        {
            // Always re-evaluate at submission, including retries. Unknown must never replace a verified audience.
            var audience = RecoveryAudience(n, now);
            var freshSummary = n with { At = audience.At, Audience = audience.Users }; Put(freshSummary);
            return freshSummary;
        }
        if (!Rules.Stale(n.At, now)) return n;
        if (n.Op == "rmlibrary") { var freshLibrary = n with { At = now }; Put(freshLibrary); return freshLibrary; }
        var item = n.Op == "add" ? Evaluate(n, failedReads, () => source.Read(n.Id!, n.FirstSeenAt, now)) : null;
        if (n.Op == "add" && item is null) { Drop(n.EventId, loss: false); return null; }
        string[] audienceNow = Evaluate(n, failedAudiences, () => source.Audience(n.Op == "add" ? n.Id : null, n.Folders, now));
        if (audienceNow.Length == 0) { if (Rules.AudienceExpired(n, now)) Drop(n.EventId, loss: false); return null; }
        var fresh = n with { At = source.AudienceEvaluatedAt(n.Op == "add" ? n.Id : null, n.Folders, now), Audience = audienceNow }; Put(fresh); return fresh;
    }
    internal Notice? ApplyDecision(LibraryLanes.Decision decision, long at, long now)
    {
        var n = decision.Notice;
        if (!State.Notices.TryGetValue(n.EventId, out var current) || current.Stage != "outbox" ||
            n.EnqueuedSeq != current.EnqueuedSeq || n.OutageId != current.OutageId || Rules.Expired(current, now)) return null;
        if (n.Op == "rmlibrary") return n with { At = now };
        if (decision.Gone) { Drop(n.EventId, loss: false); return null; }
        emptyOutbox.Remove(n.EventId);
        var audience = Evaluate(n, failedAudiences, () => decision.Failure == null ? decision.Audience : throw decision.Failure);
        if (audience.Length == 0 && n.Op != "summary")
        {
            if (Rules.AudienceExpired(n, now)) Drop(n.EventId, loss: false);
            else emptyOutbox.Add(n.EventId);
            return null;
        }
        return Prepare(current, now) is { } ready ? ready with { At = at, Audience = audience } : null;
    }

    internal void PruneSetups(IReadOnlySet<string> available)
    {
        var retired = State.Recoveries.Keys.Concat(State.Bindings.Values.Select(b => b.SetupHash)).Concat(State.Notices.Values.Select(n => n.SetupHash))
            .Distinct(StringComparer.Ordinal).Where(s => !available.Contains(s)).ToArray();
        foreach (string setup in retired)
        {
            foreach (var n in State.Notices.Values.Where(n => n.SetupHash == setup)) CancelNotice(n.EventId);
            long dropped = State.Notices.Values.Count(n => n.SetupHash == setup);
            journal.Commit(new Change { Kind = "unsetup", Key = setup }, new() { Kind = "health", Health = State.Health with { Dropped = State.Health.Dropped + dropped } });
        }
    }
    private bool HasEnvelope(string outage) => State.Notices.Values.Any(n => n.Op == "summary" && n.OutageId == outage);

    internal Recovery BeginRecovery(string setup, long now)
    {
        if (State.Recoveries.TryGetValue(setup, out var ongoing) && now - ongoing.CutoffAt < 86400 &&
            (!ongoing.Complete || ongoing.HasAddition && !ongoing.Emitted)) return ongoing;
        // A sealed outage travels with its own profile envelopes and evidence.
        // Only the current discovery pass needs the per-setup recovery slot.
        var recovery = new Recovery(Identity.EventId(), setup, now);
        if (ongoing == null || HasEnvelope(ongoing.Id)) journal.Commit(new Change { Kind = "recovery", Recovery = recovery });
        else journal.Commit(new Change { Kind = "unoutage", Key = ongoing.Id }, new() { Kind = "recovery", Recovery = recovery });
        return recovery;
    }
    internal void RecoverAddition(Notice n, long now)
    {
        if (State.Notices.TryGetValue(n.EventId, out var current)) n = current;
        var recovery = State.Recoveries.GetValueOrDefault(n.SetupHash) ?? BeginRecovery(n.SetupHash, now);
        // Once assigned, delayed metadata/sender work cannot turn the same discovery into another outage.
        if (n.OutageId is not null && n.OutageId != recovery.Id) return;
        if (n.OutageId is null && (recovery.Complete || now - recovery.CutoffAt >= 86400)) recovery = BeginRecovery(n.SetupHash, now);

        var item = new RecoveryItem(n.Id!, recovery.Id, n.SetupHash, n.EventId);
        List<Change> changes = [];
        if (n.OutageId is null) changes.Add(new() { Kind = "notice", Notice = n with { OutageId = recovery.Id } });
        if (!recovery.HasAddition) changes.Add(new() { Kind = "recovery", Recovery = recovery with { HasAddition = true } });
        if (!State.RecoveryItems.ContainsKey(item.Key) && State.RecoveryItems.Count < State.IndexCapacity) changes.Add(new() { Kind = "recoveryItem", RecoveryItem = item });
        if (changes.Count != 0) journal.Commit(changes.ToArray());
    }
    internal sealed record Evidence(string[] Items, string[] Expected);
    internal Evidence SummaryEvidence(Notice summary, long now)
    {
        // Small outages are checked entirely in the handoff call. For larger
        // ones collect witnesses incrementally, then verify those in that call.
        string outage = summary.OutageId!;
        if (!summaryAudiences.ContainsKey(outage))
        {
            var items = State.RecoveryItems.Values.Where(i => i.OutageId == outage).Select(i => i.Id).Take(101).ToArray();
            if (items.Length <= 100) return new(items, []);
        }
        var proof = RecoveryAudience(summary, now);
        return new(proof.Witnesses, proof.Users);
    }

    private (string[] Users, long At, string[] Witnesses) RecoveryAudience(Notice summary, long now)
    {
        string outage = summary.OutageId!;
        if (!summaryAudiences.TryGetValue(outage, out var cursor))
        {
            if (summaryAudiences.Count >= 20) summaryAudiences.Remove(summaryAudiences.Keys.First());
            cursor = new(State.RecoveryItems.Values.Where(i => i.OutageId == outage).Select(i => i.Id).ToArray());
            summaryAudiences[outage] = cursor;
        }
        void Evaluate(string id)
        {
            try
            {
                var audience = this.Evaluate(summary, failedAudiences, () => source.RecoveryAccess(id, now), id);
                long at = source.AudienceEvaluatedAt(id, now);
                foreach (var user in audience)
                    if (!cursor.Proofs.TryGetValue(user, out var proof) || at > proof.At) cursor.Proofs[user] = (id, at);
            }
            catch (LibraryPendingException) { cursor.Pending.Enqueue(id); }
            catch (Exception ex) when (LookupFailed(ex)) { cursor.Pending.Enqueue(id); throw; }
        }
        int queued = cursor.Pending.Count;
        for (int i = 0; i < queued && BudgetAvailable(); i++) Evaluate(cursor.Pending.Dequeue());
        while (cursor.Next < cursor.Items.Length && cursor.Pending.Count < 16 && BudgetAvailable()) Evaluate(cursor.Items[cursor.Next++]);
        if (cursor.Pending.Count != 0 || cursor.Next != cursor.Items.Length) throw new LibraryPendingException();
        var latest = State.RecoveryItems.Values.Where(i => i.OutageId == outage).Select(i => i.Id).ToArray();
        if (latest.Length > cursor.Items.Length) { cursor.Items = latest; throw new LibraryPendingException(); }
        // Revisit the titles that provided an early grant instead of silently losing
        // that user when a large recovery takes longer than the freshness window.
        var stale = cursor.Proofs.Where(p => Rules.Stale(p.Value.At, now)).ToArray();
        if (stale.Length != 0)
        {
            foreach (var id in stale.Select(p => p.Value.Item).Distinct()) cursor.Pending.Enqueue(id);
            foreach (var pair in stale) cursor.Proofs.Remove(pair.Key);
            throw new LibraryPendingException();
        }
        summaryAudiences.Remove(outage);
        return (cursor.Proofs.Keys.Order(StringComparer.Ordinal).ToArray(),
            cursor.Proofs.Count == 0 ? now : Math.Min(now, cursor.Proofs.Values.Min(p => p.At)),
            cursor.Proofs.Values.Select(p => p.Item).Distinct().ToArray());
    }
    internal void AdvanceRecovery(string setup, long now, bool complete, bool waitForApproval = false)
    {
        if (!State.Recoveries.TryGetValue(setup, out var recovery)) return;
        if (!recovery.Emitted && now - recovery.CutoffAt >= 86400)
        {
            ExpireUnissued(recovery);
            return;
        }
        if (complete && !recovery.Complete) { recovery = recovery with { Complete = true }; journal.Commit(new Change { Kind = "recovery", Recovery = recovery }); }
        if (waitForApproval || !recovery.HasAddition || recovery.Emitted || !recovery.Complete && now - recovery.CutoffAt < 600) return;
        var profiles = State.Bindings.Values.Where(b => b.SetupHash == setup).Select(b => b.Profile).Distinct().Order(StringComparer.Ordinal).ToArray();
        if (profiles.Length == 0) return; // Retain until a bound profile exists; never invent a recipient.
        // Persist the complete transport envelope set and emission marker atomically in bounded chunks.
        foreach (string profile in profiles)
        {
            if (!BudgetAvailable()) return;
            string eventId = Identity.Hash(recovery.Id + ":" + profile)[..32];
            if (State.Notices.ContainsKey(eventId)) continue;
            Put(new Notice { EventId = eventId, Op = "summary", Stage = "outbox", ReadyAt = now, SetupHash = setup, QueuedAt = now, FirstSeenAt = recovery.StartedAt, Origin = "recovery", OutageStart = recovery.StartedAt, OutageId = recovery.Id, Profile = profile, PresentationKey = Identity.PresentationKey(serverKey, profile), At = now });
        }
        journal.Commit(new Change { Kind = "recovery", Recovery = recovery with { Emitted = true } });
    }
    private void ExpireUnissued(Recovery recovery)
    {
        if (!recovery.HasAddition) return;
        foreach (var n in State.Notices.Values.Where(n => n.Op == "summary" && n.OutageId == recovery.Id).ToArray())
            Retire(n.EventId);
        journal.Commit(new Change { Kind = "unoutage", Key = recovery.Id },
            new() { Kind = "recovery", Recovery = recovery with { HasAddition = false, Complete = true } });
    }

    public void Sweep(long now)
    {
        foreach (var n in State.Notices.Values.Where(n => Rules.Expired(n, now)).ToArray())
        {
            if (!BudgetAvailable()) { WorkPending = true; break; }
            // Renew only an outstanding profile, once. ReadyAt preserves its real
            // backlog age and the original identity survives a lost acknowledgement.
            if (n.Op == "summary" && n.QueuedAt == n.ReadyAt && now - n.ReadyAt < 2 * 86400 &&
                State.RecoveryItems.Values.Any(i => i.OutageId == n.OutageId))
                Put(n with { QueuedAt = n.ReadyAt + 86400, Audience = [], At = 0 });
            else Drop(n.EventId);
        }
        foreach (var r in State.Recoveries.Values.Where(r => !r.Emitted && r.HasAddition && now - r.CutoffAt >= 86400).ToArray())
            ExpireUnissued(r);
        if (sweepEvidence)
        {
            sweepEvidence = false;
            var retained = State.Notices.Values.Where(n => n.Op == "summary").Select(n => n.OutageId)
                .Concat(State.Recoveries.Values.Where(r => !r.Emitted).Select(r => r.Id)).ToHashSet();
            foreach (string id in State.RecoveryItems.Values.Select(i => i.OutageId).Distinct().Where(id => !retained.Contains(id)).ToArray())
            {
                if (!BudgetAvailable()) { sweepEvidence = WorkPending = true; break; }
                journal.Commit(new Change { Kind = "unoutage", Key = id });
            }
        }
        foreach (var t in State.Tombstones.Values.Where(t => now - t.At >= 86400).ToArray()) { if (!BudgetAvailable()) { WorkPending = true; break; } journal.Commit(new Change() { Kind = "untombstone", Key = t.Id }); }
        // Allow delayed ready additions to match older removals; keep 20 minutes of history.
        foreach (var a in State.Additions.Values.Where(a => now - a.At > 1800).ToArray()) { if (!BudgetAvailable()) { WorkPending = true; break; } journal.Commit(new Change() { Kind = "unaddition", Key = a.Id }); }
    }
    public void Acknowledge(HashSet<string> ids, long now)
    {
        foreach (var chunk in ids.Chunk(200))
        {
            foreach (string id in chunk) CancelNotice(id);
            journal.Commit(chunk.Select(id => new Change { Kind = "retire", Key = id }).Append(new() { Kind = "health", Health = State.Health with { LastAckAt = now } }).ToArray());
        }
    }
}
