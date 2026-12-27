using System.Text.Json.Serialization;
using System.Text.Json;

namespace Jellyfin.Plugin.JellySeeNotifications.Core;

public sealed record CoverageProof(string Id, [property: JsonConverter(typeof(CoverageConverter))] string[] Folders);
public sealed record Title(string Id, string Type, string[] Folders, string? ProviderDigest, long Seq, int Life);
public sealed record Lifecycle(string Id, int Life);
public sealed record AddObligation(string EventId, long FirstSeenAt, string SetupHash, string? OutageId = null, long EnqueuedSeq = 0, string? CoverageId = null);
public sealed record Tombstone(string Id, long Seq, long At, int Life, AddObligation? UnannouncedAdd = null);
public sealed record Addition(string Id, string Type, string[] Folders, string? ProviderDigest, long At, string SetupHash = "");
// Directory and location fingerprints preserve rename detection without persisting filesystem paths.
public sealed record Library(string DirectoryKey, string Id, string[] Locations, bool Enabled, bool BaselineComplete, long CoveredUntil = 0);
public sealed record Health(long Dropped = 0, long? LastAckAt = null, bool IndexFull = false, long ReportedDropped = 0, long QuietThroughSeq = -1, string? ClockCorrectionId = null);
public sealed record Change
{
    public string Kind { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExcludePendingReadds { get; init; }
    public Notice? Notice { get; init; }
    public CoverageProof? Coverage { get; init; }
    public Title? Title { get; init; }
    public Lifecycle? Lifecycle { get; init; }
    public Tombstone? Tombstone { get; init; }
    public Addition? Addition { get; init; }
    public Library? Library { get; init; }
    public Health? Health { get; init; }
    public Binding? Binding { get; init; }
    public Recovery? Recovery { get; init; }
    public RecoveryItem? RecoveryItem { get; init; }
    public string? Key { get; init; }
}

public sealed class State
{
    public const int Capacity = 5000;
    public const int CoverageFolderCapacity = 64_000;
    public Dictionary<string, CoverageProof> Coverages { get; } = new(StringComparer.Ordinal);
    public const int IndexCapacity = 200_000;
    public const int LifecycleCapacity = 1_000_000;
    public Dictionary<string, int> Lifecycles { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, Notice> Notices { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, Title> Index { get; } = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Type, string Digest), int> providerCounts = new();
    internal bool HasOtherEdition(Title title) => title.ProviderDigest is { } digest &&
        providerCounts.GetValueOrDefault((title.Type, digest)) >
        (Index.TryGetValue(title.Id, out var current) && current.Type == title.Type && current.ProviderDigest == digest ? 1 : 0);

    private void CountProvider(Title? title, int delta)
    {
        if (title?.ProviderDigest is not { } digest) return;
        var key = (title.Type, digest);
        int count = providerCounts.GetValueOrDefault(key) + delta;
        if (count == 0) providerCounts.Remove(key);
        else providerCounts[key] = count;
    }
    public Dictionary<string, Tombstone> Tombstones { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, Addition> Additions { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, Library> Libraries { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, Binding> Bindings { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, Recovery> Recoveries { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, RecoveryItem> RecoveryItems { get; } = new(StringComparer.Ordinal);
    public Health Health { get; private set; } = new();
    public long Seq { get; set; }
    public HashSet<string> DiscoveryKnowledge() => Index.Keys.Concat(Notices.Values
        .Where(n => n.Op == "add" && n.Id is not null && n.Life >= Lifecycles.GetValueOrDefault(n.Id))
        .Select(n => n.Id!)).ToHashSet(StringComparer.Ordinal);
    public void Transaction(Change[] changes, bool dryRun = false)
    {
        if (changes.Length is 0 or > 256) throw new InvalidDataException("Transaction cap");
        foreach (var change in changes) ValidateChangeShape(change);
        // Save only touched keys. Bulk and library-route rewrites are rare and touch a bounded set.
        bool bulkRewrite = changes.Any(c => c.Kind is "bulk" or "unsetup" or "reroute");
        var noticeKeys = changes.SelectMany(c => c.Kind is "notice" or "bulk" ? new[] { c.Notice?.EventId ?? throw new InvalidDataException() } : c.Kind == "retire" ? new[] { c.Key! } : Array.Empty<string>()).Distinct().ToArray();
        var allNotices = bulkRewrite ? new Dictionary<string, Notice>(Notices, StringComparer.Ordinal) : null;
        var directTitleKeys = changes.Where(c => c.Kind is "title" or "remove").Select(c => c.Title?.Id ?? c.Tombstone!.Id);
        var titleKeys = (changes.Any(c => c.Kind is "unroute" or "reroute") ? Index.Keys.Concat(directTitleKeys) : directTitleKeys).Distinct().ToArray();
        var tombKeys = changes.Where(c => c.Kind is "remove" or "untombstone").Select(c => c.Tombstone?.Id ?? c.Key!).Distinct().ToArray();
        var addKeys = changes.Where(c => c.Kind is "addition" or "unaddition").Select(c => c.Addition?.Id ?? c.Key!).Distinct().ToArray();
        var libKeys = changes.Where(c => c.Kind is "library" or "unlibrary").Select(c => c.Library?.DirectoryKey ?? c.Key!).Distinct().ToArray();
        var lifeKeys = changes.Where(c => c.Kind is "remove" or "life").Select(c => c.Tombstone?.Id ?? c.Lifecycle!.Id).Distinct().ToArray();
        var lifeSaved = lifeKeys.ToDictionary(k => k, k => Lifecycles.TryGetValue(k, out int value) ? (int?)value : null);
        void RestoreLives() { foreach (var pair in lifeSaved) { if (pair.Value is { } life) Lifecycles[pair.Key] = life; else Lifecycles.Remove(pair.Key); } }
        var ns = Capture(Notices, noticeKeys); var ts = Capture(Index, titleKeys); var ds = Capture(Tombstones, tombKeys);
        var setupsRemoved = changes.Where(c => c.Kind == "unsetup").Select(c => c.Key!).ToHashSet(StringComparer.Ordinal);
        var outagesRemoved = changes.Where(c => c.Kind == "unoutage").Select(c => c.Key!).ToHashSet(StringComparer.Ordinal);
        var bindingKeys = changes.Where(c => c.Binding is not null || c.Kind == "unbinding").Select(c => c.Binding?.Key ?? c.Key!);
        if (setupsRemoved.Count != 0) bindingKeys = bindingKeys.Concat(Bindings.Values.Where(b => setupsRemoved.Contains(b.SetupHash)).Select(b => b.Key));
        var bindings = Capture(Bindings, bindingKeys.Distinct(StringComparer.Ordinal));
        var recoveries = Capture(Recoveries, changes.Where(c => c.Recovery is not null).Select(c => c.Recovery!.SetupHash).Concat(setupsRemoved).Distinct(StringComparer.Ordinal));
        var itemKeys = changes.Where(c => c.RecoveryItem is not null || c.Kind == "unrecoveryItem").Select(c => c.RecoveryItem?.Key ?? c.Key!);
        if (setupsRemoved.Count != 0 || outagesRemoved.Count != 0)
            itemKeys = itemKeys.Concat(RecoveryItems.Values.Where(r => setupsRemoved.Contains(r.SetupHash) || outagesRemoved.Contains(r.OutageId)).Select(r => r.Key));
        var recoveryItems = Capture(RecoveryItems, itemKeys.Distinct(StringComparer.Ordinal));
        void RestoreRecovery() { Restore(Bindings, bindings); Restore(Recoveries, recoveries); Restore(RecoveryItems, recoveryItems); }
        var proofs = Capture(Coverages, changes.Where(c => c.Kind is "coverage" or "uncoverage").Select(c => c.Coverage?.Id ?? c.Key!).Distinct(StringComparer.Ordinal));
        var adds = Capture(Additions, addKeys); var libs = Capture(Libraries, libKeys); var health = Health;
        void RestoreNotices()
        {
            if (allNotices is null) Restore(Notices, ns);
            else { Notices.Clear(); foreach (var pair in allNotices) Notices.Add(pair.Key, pair.Value); }
        }
        try
        {
            foreach (var c in changes)
            {
                ApplyCore(c);
                // Recovery rows change only this count. Recounting every
                // notice and proof for every row can time out a large replay.
                if (c.Kind != "recoveryItem") ValidateInvariants();
                else if (RecoveryItems.Count > IndexCapacity) throw new InvalidDataException("Recovery cap");
            }
            ValidateInvariants();
        }
        catch { Restore(Coverages, proofs); RestoreRecovery(); RestoreNotices(); Restore(Index, ts); Restore(Tombstones, ds); Restore(Additions, adds); Restore(Libraries, libs); Health = health; RestoreLives(); throw; }
        if (dryRun) { Restore(Coverages, proofs); RestoreRecovery(); RestoreNotices(); Restore(Index, ts); Restore(Tombstones, ds); Restore(Additions, adds); Restore(Libraries, libs); Health = health; RestoreLives(); }
        else foreach (var (id, oldTitle) in ts)
        {
            CountProvider(oldTitle, -1);
            CountProvider(Index.GetValueOrDefault(id), 1);
        }
    }
    private static void ValidateChangeShape(Change c)
    {
        // Extraneous payloads must not redirect the rollback key capture away
        // from the record that ApplyCore will actually mutate.
        if (c is null || c.ExcludePendingReadds && c.Kind != "bulk" || (c.Notice is not null) != (c.Kind is "notice" or "bulk") ||
            (c.Title is not null) != (c.Kind == "title") ||
            (c.Coverage is not null) != (c.Kind == "coverage") ||
            (c.Lifecycle is not null) != (c.Kind == "life") ||
            (c.Tombstone is not null) != (c.Kind == "remove") ||
            (c.Addition is not null) != (c.Kind == "addition") ||
            (c.Library is not null) != (c.Kind == "library") ||
            (c.Health is not null) != (c.Kind == "health") ||
            (c.Binding is not null) != (c.Kind == "binding") ||
            (c.Recovery is not null) != (c.Kind == "recovery") ||
            (c.RecoveryItem is not null) != (c.Kind == "recoveryItem") ||
            (c.Key is not null) != (c.Kind is "bulk" or "retire" or "untombstone" or "unaddition" or "unroute" or "reroute" or "unlibrary" or "unrecoveryItem" or "unsetup" or "unbinding" or "unoutage" or "uncoverage"))
            throw new InvalidDataException("Invalid change shape");
    }
    private static Dictionary<string, T?> Capture<T>(Dictionary<string, T> source, IEnumerable<string> keys) where T : class => keys.ToDictionary(k => k, k => source.GetValueOrDefault(k), StringComparer.Ordinal);
    private static void Restore<T>(Dictionary<string, T> target, Dictionary<string, T?> saved) where T : class
    { foreach (var pair in saved) { if (pair.Value is null) target.Remove(pair.Key); else target[pair.Key] = pair.Value; } }
    public void Apply(Change c) => Transaction([c]);
    public void ValidateInvariants()
    {
        int outbox = Notices.Values.Count(n => n.Stage == "outbox");
        if (Coverages.Count > Capacity || Coverages.Values.Sum(p => p.Folders.Length) > CoverageFolderCapacity || outbox > Capacity || Notices.Count - outbox > Capacity || Notices.Count > 2 * Capacity ||
            Index.Count > IndexCapacity || Tombstones.Count > IndexCapacity || Additions.Count > Capacity ||
            Bindings.Count > 10_000 || Recoveries.Count > 20 || RecoveryItems.Count > IndexCapacity || Lifecycles.Count > LifecycleCapacity || Libraries.Count > 2000)
            throw new InvalidDataException("State cap");
    }
    private void ValidateNotice(Notice notice)
    {
        Wire.Validate(notice);
        if (!Coverage(notice.CoverageId) || notice.ReadyAt < 0 || notice.EnqueuedSeq < 0 || !Digest(notice.ProviderDigest) || !Setup(notice.SetupHash) || notice.Stage is not ("pendingAdd" or "pendingRemove" or "outbox") ||
            notice.Stage == "pendingAdd" && notice.Op != "add" || notice.Stage == "pendingRemove" && notice.Op != "rm")
            throw new InvalidDataException("Invalid notice state");
    }
    private bool Coverage(string? id) => string.IsNullOrEmpty(id) || Coverages.ContainsKey(id);
    private static bool Setup(string? value) => value is not null && (value.Length == 0 || value.Length == 64 && value.All(Uri.IsHexDigit));
    private void ApplyCore(Change c)
    {
        switch (c.Kind)
        {
            case "coverage":
                var proof = c.Coverage!;
                if (proof.Folders.Length > 2000 || proof.Folders.Any(f => !Identity.IsId(f)) || !proof.Folders.SequenceEqual(proof.Folders.Distinct().Order(StringComparer.Ordinal)) || proof.Id != Identity.Hash(string.Concat(proof.Folders))) throw new InvalidDataException("Invalid coverage");
                Coverages[proof.Id] = proof; break;
            case "uncoverage":
                if (Notices.Values.Any(n => n.CoverageId == c.Key) || Tombstones.Values.Any(t => t.UnannouncedAdd?.CoverageId == c.Key)) throw new InvalidDataException("Referenced coverage");
                Coverages.Remove(c.Key!); break;
            case "notice":
                if (c.Notice is null) throw new InvalidDataException();
                ValidateNotice(c.Notice);
                if (Notices.TryGetValue(c.Notice.EventId, out var prior) && (prior.FirstSeenAt != c.Notice.FirstSeenAt || prior.Origin != c.Notice.Origin || prior.EnqueuedSeq != c.Notice.EnqueuedSeq ||
                    prior.CoverageId != c.Notice.CoverageId)) throw new InvalidDataException("Immutable provenance");
                Notices[c.Notice.EventId] = c.Notice;
                break;
            case "bulk":
                var bulk = c.Notice ?? throw new InvalidDataException();
                ValidateNotice(bulk);
                if (bulk.Op != "rmbulk" || bulk.Stage != "outbox" || !long.TryParse(c.Key, out long end) || end < bulk.QueuedAt || end - bulk.QueuedAt > 600)
                    throw new InvalidDataException("Invalid bulk window");
                var bulkHolds = c.ExcludePendingReadds ? Rules.PendingReadds(Notices.Values, Index) : null;
                var members = Notices.Values.Where(n => n.Stage == "pendingRemove" && (bulkHolds is null || !Rules.AwaitingReadd(n, bulkHolds)) && n.SetupHash == bulk.SetupHash && n.Origin == bulk.Origin && n.Quiet == bulk.Quiet && n.QueuedAt >= bulk.QueuedAt && n.QueuedAt <= end && n.Folders.Contains(bulk.Folders[0])).ToArray();
                if (members.Length <= 200 || bulk.Count != members.Length || !members.Any(n => n.EventId == bulk.EventId))
                    throw new InvalidDataException("Invalid bulk members");
                foreach (var member in members)
                {
                    Notices.Remove(member.EventId);
                    var rest = member.Folders.Where(f => f != bulk.Folders[0]).ToArray();
                    if (rest.Length != 0)
                    {
                        var replacement = member with { EventId = Identity.Hash(member.EventId + ":" + bulk.Folders[0])[..32], Folders = rest };
                        Notices[replacement.EventId] = replacement;
                    }
                }
                Notices[bulk.EventId] = bulk;
                break;
            case "retire": Notices.Remove(RequireId(c.Key)); break;
            case "title":
                var t = c.Title ?? throw new InvalidDataException();
                if (!Identity.IsId(t.Id) || !Wire.Types.Contains(t.Type) || t.Folders.Length > 4 || t.Folders.Any(f => !Identity.IsId(f)) || t.Life < 0 || t.Seq < 0 || !Digest(t.ProviderDigest)) throw new InvalidDataException();
                if (!Tombstones.TryGetValue(t.Id, out var dead) || dead.Seq < t.Seq) Index[t.Id] = t;
                if (Index.Count > IndexCapacity) throw new InvalidDataException("Index cap");
                break;
            case "life":
                var lifecycle = c.Lifecycle ?? throw new InvalidDataException();
                RequireId(lifecycle.Id); if (lifecycle.Life < 1) throw new InvalidDataException();
                if (!Lifecycles.ContainsKey(lifecycle.Id) && Lifecycles.Count >= LifecycleCapacity) throw new InvalidDataException("Lifecycle cap");
                Lifecycles[lifecycle.Id] = lifecycle.Life;
                break;
            case "remove":
                var tomb = c.Tombstone ?? throw new InvalidDataException();
                RequireId(tomb.Id); if (tomb.Life < 0 || tomb.Seq < 0 || tomb.At < 0) throw new InvalidDataException();
                if (tomb.UnannouncedAdd is { } owed && (!Identity.IsId(owed.EventId) || owed.FirstSeenAt < 0 || owed.EnqueuedSeq < 0 || !Setup(owed.SetupHash) || !Coverage(owed.CoverageId) || owed.OutageId is not null && !Identity.IsId(owed.OutageId))) throw new InvalidDataException();
                if (!Lifecycles.ContainsKey(tomb.Id) && Lifecycles.Count >= LifecycleCapacity) throw new InvalidDataException("Lifecycle cap");
                Lifecycles[tomb.Id] = Math.Max(Lifecycles.GetValueOrDefault(tomb.Id), tomb.Life);
                Tombstones[tomb.Id] = tomb; Index.Remove(tomb.Id);
                if (Tombstones.Count > IndexCapacity) throw new InvalidDataException("Tombstone cap");
                break;
            case "untombstone": Tombstones.Remove(RequireId(c.Key)); break;
            case "addition":
                var a = c.Addition ?? throw new InvalidDataException();
                RequireId(a.Id); if (a.At < 0 || !Setup(a.SetupHash) || !Wire.Types.Contains(a.Type) || !Digest(a.ProviderDigest) || a.Folders.Length > 4 || a.Folders.Any(f => !Identity.IsId(f))) throw new InvalidDataException();
                Additions[a.Id] = a; if (Additions.Count > Capacity) throw new InvalidDataException("History cap"); break;
            case "unaddition": Additions.Remove(RequireId(c.Key)); break;
            case "library":
                var lib = c.Library ?? throw new InvalidDataException();
                RequireId(lib.Id);
                if (lib.DirectoryKey.Length != 64 || !lib.DirectoryKey.All(Uri.IsHexDigit) || lib.Locations.Length > 1024 || lib.Locations.Any(l => l.Length != 64 || !l.All(Uri.IsHexDigit))) throw new InvalidDataException();
                Libraries[lib.DirectoryKey] = lib;
                if (Libraries.Count > 2000) throw new InvalidDataException("Library cap"); break;
            case "reroute":
                var pair = (c.Key ?? "").Split(':');
                if (pair.Length != 2) throw new InvalidDataException();
                RequireId(pair[0]); RequireId(pair[1]);
                foreach (var title in Index.Values.Where(t => t.Folders.Contains(pair[0])).ToArray())
                    Index[title.Id] = title with { Folders = title.Folders.Select(f => f == pair[0] ? pair[1] : f).Distinct().Order().ToArray() };
                foreach (var work in Notices.Values.Where(n => n.Op is "rm" or "rmbulk" && n.Folders.Contains(pair[0])).ToArray())
                    Notices[work.EventId] = work with { Folders = work.Folders.Select(f => f == pair[0] ? pair[1] : f).Distinct().Order().ToArray() };
                break;
            case "unroute":
                string folder = RequireId(c.Key);
                foreach (var title in Index.Values.Where(t => t.Folders.Contains(folder)).ToArray())
                {
                    string[] rest = title.Folders.Where(f => f != folder).ToArray();
                    if (rest.Length == 0) Index.Remove(title.Id);
                    else Index[title.Id] = title with { Folders = rest };
                }
                break;
            case "unlibrary": Libraries.Remove(c.Key ?? throw new InvalidDataException()); break;
            case "unoutage":
                RequireId(c.Key);
                foreach (var key in RecoveryItems.Values.Where(r => r.OutageId == c.Key).Select(r => r.Key).ToArray()) RecoveryItems.Remove(key);
                break;
            case "unsetup":
                if (!Setup(c.Key)) throw new InvalidDataException();
                foreach (var key in Notices.Values.Where(n => n.SetupHash == c.Key).Select(n => n.EventId).ToArray()) Notices.Remove(key);
                foreach (var key in Bindings.Values.Where(n => n.SetupHash == c.Key).Select(n => n.Key).ToArray()) Bindings.Remove(key);
                foreach (var key in RecoveryItems.Values.Where(n => n.SetupHash == c.Key).Select(n => n.Key).ToArray()) RecoveryItems.Remove(key);
                Recoveries.Remove(c.Key!); break;
            case "unbinding":
                if (c.Key is null || c.Key.Length != 97 || c.Key[64] != ':' || !Setup(c.Key[..64]) || !Identity.IsId(c.Key[65..])) throw new InvalidDataException();
                Bindings.Remove(c.Key); break;
            case "binding":
                var binding = c.Binding!;
                if (binding.BoundAt < 0 || binding.Sequence < 0 || !Identity.IsId(binding.Registration) || !Binding.ValidProfile(binding.Profile) || binding.UserHash.Length != 16 || !binding.UserHash.All(Uri.IsHexDigit) || !Setup(binding.SetupHash)) throw new InvalidDataException();
                Bindings[binding.Key] = binding; break;
            case "recovery":
                var recovery = c.Recovery!;
                if (!Identity.IsId(recovery.Id) || !Setup(recovery.SetupHash) || recovery.StartedAt < 0) throw new InvalidDataException();
                Recoveries[recovery.SetupHash] = recovery; break;
            case "recoveryItem":
                var recovered = c.RecoveryItem!;
                RequireId(recovered.Id); RequireId(recovered.OutageId);
                if (!Setup(recovered.SetupHash) || recovered.EventId is not null && !Identity.IsId(recovered.EventId)) throw new InvalidDataException();
                RecoveryItems[recovered.Key] = recovered; break;
            case "unrecoveryItem": RecoveryItems.Remove(c.Key!); break;
            case "health": Health = c.Health ?? throw new InvalidDataException(); if (Health.Dropped < 0 || Health.ReportedDropped < 0 || Health.ReportedDropped > Health.Dropped) throw new InvalidDataException(); break;
            default: throw new InvalidDataException("Unknown journal operation");
        }
    }
    private static bool Digest(string? d) => d is null || d.Length == 16 && d.All(Uri.IsHexDigit);
    private static string RequireId(string? id) => Identity.IsId(id) ? id! : throw new InvalidDataException();
    // Called only at the atomic snapshot boundary. FirstSeenAt, outage identity
    // and acknowledgement times are observations, not scheduling deadlines.
    internal void RebaseClock(string id, long delta)
    {
        long Shift(long at) => Math.Max(0, at + delta);
        Health = Health with { ClockCorrectionId = id, QuietThroughSeq = Math.Max(Health.QuietThroughSeq, Seq) };
        foreach (var (key, n) in Notices)
            Notices[key] = n with { QueuedAt = Shift(n.QueuedAt), ReadyAt = Shift(n.ReadyAt),
                HoldUntil = n.HoldUntil == 0 ? 0 : Shift(n.HoldUntil), At = 0 };
        foreach (var (key, tomb) in Tombstones) Tombstones[key] = tomb with { At = Shift(tomb.At) };
        foreach (var (key, add) in Additions) Additions[key] = add with { At = Shift(add.At) };
        foreach (var (key, r) in Recoveries) Recoveries[key] = r with { CutoffAt = Shift(r.CutoffAt) };
        foreach (var (key, l) in Libraries)
            if (l.CoveredUntil > 0) Libraries[key] = l with { CoveredUntil = Shift(l.CoveredUntil) };
    }

    public IEnumerable<Change> Snapshot()
    {
        foreach (var proof in Coverages.Values) yield return new() { Kind = "coverage", Coverage = proof };
        yield return new() { Kind = "health", Health = Health };
        foreach (var b in Bindings.Values) yield return new() { Kind = "binding", Binding = b };
        foreach (var r in Recoveries.Values) yield return new() { Kind = "recovery", Recovery = r };
        foreach (var life in Lifecycles) yield return new() { Kind = "life", Lifecycle = new(life.Key, life.Value) };
        foreach (var t in Tombstones.Values) yield return new() { Kind = "remove", Tombstone = t };
        foreach (var t in Index.Values) yield return new() { Kind = "title", Title = t };
        foreach (var a in Additions.Values) yield return new() { Kind = "addition", Addition = a };
        foreach (var l in Libraries.Values) yield return new() { Kind = "library", Library = l };
        foreach (var r in RecoveryItems.Values) yield return new() { Kind = "recoveryItem", RecoveryItem = r };
        foreach (var n in Notices.Values) yield return new() { Kind = "notice", Notice = n };
    }
}

public static class Rules
{
    public const int MoveWindow = 600;
    public static ILookup<(string? Id, string Setup), Notice> PendingReadds(IEnumerable<Notice> notices, IReadOnlyDictionary<string, Title> index) => notices.Where(a => a.Stage == "pendingAdd" && !index.ContainsKey(a.Id!)).ToLookup(a => (a.Id, a.SetupHash));
    public static bool AwaitingReadd(Notice removal, ILookup<(string? Id, string Setup), Notice> pending) => pending[(removal.Id, removal.SetupHash)].Any(a => a.QueuedAt >= removal.QueuedAt && a.QueuedAt - removal.QueuedAt < MoveWindow);
    public static bool Audible(Notice n, long now) => n.Origin == "live" && !n.Quiet && now - n.FirstSeenAt <= 1800 && n.FirstSeenAt <= now + 120;
    public static bool Ready(string type, bool providers, bool refreshed, long queuedAt, long now) =>
        now - queuedAt >= 900 || refreshed && (type is "Book" or "AudioBook" || providers);
    public static bool Stale(long at, long now) => at < now - 1200 || at > now + 120;
    public static bool Expired(Notice n, long now) => now - n.QueuedAt >= 86400;
    public static bool AudienceExpired(Notice n, long now) => now - n.QueuedAt >= 1800;
    public static bool Upgrade(Notice removal, Addition add) => removal.Id != add.Id && removal.Type == add.Type &&
        !string.IsNullOrEmpty(removal.ProviderDigest) && removal.ProviderDigest == add.ProviderDigest &&
        Math.Abs(removal.QueuedAt - add.At) <= MoveWindow && removal.SetupHash == add.SetupHash;
    public static bool Bulk(IEnumerable<Notice> removals, string folder) => removals.Count(n => n.Op == "rm" && n.Folders.Contains(folder)) > 200;
}

public sealed record InventoryResult(bool Complete, int EmptyPolls, Library[] Current, Library[] Removed);
public static class InventoryRules
{
    public static InventoryResult Evaluate(IReadOnlyCollection<Library> previous, Library[] current, bool strictComplete, int emptyPolls)
    {
        // Leave room for a complete v6 recovery suffix even if every
        // tombstone retains an original addition. Each library envelope
        // costs at most 512 bytes plus 69 per escaped location hash.
        if (current.Sum(l => 512L + 69L * l.Locations.Length) > 28L * 1024 * 1024)
            return new(false, 0, [], []);
        if (!strictComplete || current.Select(l => l.DirectoryKey).Distinct().Count() != current.Length || current.Select(l => l.Id).Distinct().Count() != current.Length)
            return new(false, 0, [], []);
        if (current.Length == 0 && previous.Count != 0 && emptyPolls == 0) return new(false, 1, [], []);
        var missing = previous.Where(o => !current.Any(n => n.DirectoryKey == o.DirectoryKey)).ToArray();
        var added = current.Where(n => !previous.Any(o => o.DirectoryKey == n.DirectoryKey)).ToArray();
        var renames = new Dictionary<string, Library>(StringComparer.Ordinal);
        foreach (var candidate in added)
        {
            var matches = missing.Where(o => candidate.Locations.Length != 0 && o.Locations.Order().SequenceEqual(candidate.Locations.Order())).ToArray();
            // Only a unique disappearing/new pair is a rename. An unchanged library sharing
            // the same paths must never hide the deletion of its neighbour.
            if (matches.Length == 1 && added.Count(n => n.Locations.Order().SequenceEqual(candidate.Locations.Order())) == 1)
                renames[candidate.DirectoryKey] = matches[0];
        }
        var removed = missing.Where(old => !renames.Values.Contains(old)).ToArray();
        var normalized = current.Select(n =>
        {
            var old = previous.FirstOrDefault(o => o.DirectoryKey == n.DirectoryKey) ?? renames.GetValueOrDefault(n.DirectoryKey);
            if (old is null) return n;
            bool sameRoots = old.Locations.SequenceEqual(n.Locations);
            return n with { Id = Identity.IsId(n.Id) ? n.Id : old.Id, BaselineComplete = sameRoots && old.BaselineComplete,
                CoveredUntil = sameRoots ? old.CoveredUntil : 0 };
        }).ToArray();
        if (normalized.Any(n => !Identity.IsId(n.Id)) || normalized.Select(n => n.Id).Distinct().Count() != normalized.Length) return new(false, 0, [], []);
        return new(true, 0, normalized, removed);
    }
}

public sealed record Binding(string Registration, string Profile, string UserHash, string SetupHash, long BoundAt = 0, long Sequence = 0)
{
    public string Key => SetupHash + ":" + Registration;
    public static bool ValidProfile(string? profile) => profile is { Length: > 0 and <= 128 } && profile.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
}
public sealed record Recovery(string Id, string SetupHash, long StartedAt, bool HasAddition = false, bool Emitted = false, bool Complete = false)
{
    private readonly long? cutoffAt;
    public long CutoffAt { get => cutoffAt ?? StartedAt; init => cutoffAt = value; }
}
public sealed record RecoveryItem(string Id, string OutageId, string SetupHash, string? EventId = null)
{
    public string Key => OutageId + ":" + Id;
}
