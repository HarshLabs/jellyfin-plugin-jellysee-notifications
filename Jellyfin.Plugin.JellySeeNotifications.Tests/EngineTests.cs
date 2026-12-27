using Jellyfin.Plugin.JellySeeNotifications.Core;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using Xunit;
using static Jellyfin.Plugin.JellySeeNotifications.Tests.ProtocolTests;

namespace Jellyfin.Plugin.JellySeeNotifications.Tests;

public sealed class EngineTests
{
    private sealed class FakeCompat : IJellyfinCompat
    {
        public Dictionary<string, BaseItem> Items { get; } = [];
        public bool HasAudience { get; set; } = true;
        public bool Refreshed { get; set; } = true;
        public bool Overflow { get; set; }
        public string[] Folders { get; set; } = [Id(8)];
        public BaseItem? Get(string id) => Items.GetValueOrDefault(id);
        public string? TitleType(BaseItem item) => "Movie";
        public bool IsTitle(BaseItem item) => true;
        public Title Describe(BaseItem item, long seq, int life) => new(item.Id.ToString("N"), "Movie", Folders, "1234567890abcdef", seq, life);
        public bool Ready(BaseItem item, long queuedAt, long now) => Rules.Ready("Movie", true, Refreshed, queuedAt, now);
        public string? Series(BaseItem item) => null;
        public string[] Users(string key) => Overflow ? throw new TooManyUsersException() : ["1234567890abcdef"];
        public string[] Audience(BaseItem? item, string[] folders, string key) => Overflow ? throw new TooManyUsersException() : HasAudience ? ["1234567890abcdef"] : [];
        public Library[] Inventory() => [];
        public IReadOnlyList<Guid> Ids(string id) => Items.Keys.Select(k => Guid.ParseExact(k, "N")).ToArray();
        public void Add(int id) => Items[Id(id)] = new Movie { Id = Guid.ParseExact(Id(id), "N") };
    }
    [Fact] public async Task ReadinessAudienceRetryAndRestartKeepId()
    {
        using var temp = new TempDirectory(); var fake = new FakeCompat { Refreshed = false }; fake.Add(1);
        using (var journal = new Journal(temp.Path))
        {
            using var lanes = new LibraryLanes(fake, "key", new ReliabilityTests.Clock());
            var engine = new Engine(journal, lanes, "key"); engine.QueueAdd(Id(1), "Movie", Id(100), 100, "");
            await engine.Advance(200); Assert.Equal("pendingAdd", journal.State.Notices[Id(100)].Stage);
        }
        using var recovered = new Journal(temp.Path); using var retry = new LibraryLanes(fake, "key", new ReliabilityTests.Clock());
        var restored = new Engine(recovered, retry, "key");
        fake.Refreshed = true; fake.HasAudience = false; await restored.Advance(400);
        Assert.Equal("pendingAdd", recovered.State.Notices[Id(100)].Stage);
        fake.HasAudience = true; retry.Invalidate(Id(1)); await restored.Advance(500);
        var notice = Assert.Single(recovered.State.Notices).Value; Assert.Equal(Id(100), notice.EventId); Assert.Equal("outbox", notice.Stage);
        Assert.Equal(500, notice.At); Assert.Equal(500, notice.ReadyAt); Assert.Single(recovered.State.Index);
    }
    [Fact] public async Task AudienceTimeoutDropsAndReportsInsteadOfSending()
    {
        using var temp = new TempDirectory(); using var journal = new Journal(temp.Path);
        var fake = new FakeCompat { HasAudience = false }; fake.Add(1); using var lanes = new LibraryLanes(fake, "key", new ReliabilityTests.Clock());
        var engine = new Engine(journal, lanes, "key");
        engine.QueueAdd(Id(1), "Movie", Id(100), 100, ""); await engine.Advance(1900);
        Assert.Empty(journal.State.Notices); Assert.Equal(1, journal.State.Health.Dropped);
    }
    [Fact] public async Task ObservedReplacementIsQuietAndStillAdvancesLifecycle()
    {
        using var temp = new TempDirectory(); using var journal = new Journal(temp.Path);
        var fake = new FakeCompat(); fake.Add(1); using var lanes = new LibraryLanes(fake, "key", new ReliabilityTests.Clock());
        var engine = new Engine(journal, lanes, "key");
        engine.Index(fake.Describe(fake.Get(Id(1))!, 0, 0)); engine.Remove(Id(1), Id(100), 1000, "");
        engine.QueueAdd(Id(1), "Movie", Id(101), 1001, ""); await engine.Advance(1002); await engine.Advance(1600, removals: true);
        Assert.All(journal.State.Notices.Values, n => Assert.True(n.Quiet));
        var add = Assert.Single(journal.State.Notices.Values, n => n.Op == "add"); Assert.Equal("add", add.Op); Assert.Equal(1, add.Life);
        Assert.Equal(1, journal.State.Index[Id(1)].Life);
    }
    [Fact] public async Task UnreadyReplacementSuppressesRemovalBeforeTheFifteenMinuteFallbackAcrossRestart()
    {
        using var temp = new TempDirectory(); var fake = new FakeCompat { Refreshed = false }; fake.Add(1); fake.Add(2);
        using (var journal = new Journal(temp.Path))
        {
            using var lanes = new LibraryLanes(fake, "key", new ReliabilityTests.Clock());
            var engine = new Engine(journal, lanes, "key"); engine.Index(fake.Describe(fake.Get(Id(1))!, 0, 0));
            engine.Remove(Id(1), Id(100), 1000, "");
            engine.QueueAdd(Id(2), "Movie", Id(101), 1001, ""); await engine.Advance(1002);
            Assert.Equal("pendingAdd", journal.State.Notices[Id(101)].Stage);
            Assert.Equal(1001, journal.State.Additions[Id(2)].At);
            // History is separately bounded and may evict this still-pending replacement.
            journal.Commit(new Change { Kind = "unaddition", Key = Id(2) }); journal.Compact();
        }
        using var restored = new Journal(temp.Path); using var retry = new LibraryLanes(fake, "key", new ReliabilityTests.Clock());
        var resumed = new Engine(restored, retry, "key");
        await resumed.Advance(1600, removals: true);
        Assert.All(restored.State.Notices.Values.Where(n => n.Op == "rm"), n => Assert.True(n.Quiet));
        Assert.Equal("pendingAdd", Assert.Single(restored.State.Notices.Values, n => n.Op == "add").Stage);
        await resumed.Advance(1901);
        var add = Assert.Single(restored.State.Notices.Values, n => n.Op == "add"); Assert.Equal("add", add.Op); Assert.Equal("outbox", add.Stage); Assert.Equal(Id(101), add.EventId);
        Assert.Equal(1, resumed.Life(Id(1)));
    }
    [Fact] public async Task QuietMoveSurvivesRemovalAcknowledgementBeforeMetadataReadinessAndRestart()
    {
        using var temp = new TempDirectory(); var fake = new FakeCompat { Refreshed = false }; fake.Add(1); fake.Add(2);
        using (var journal = new Journal(temp.Path))
        {
            using var lanes = new LibraryLanes(fake, "key", new ReliabilityTests.Clock());
            var engine = new Engine(journal, lanes, "key"); engine.Index(fake.Describe(fake.Get(Id(1))!, 0, 0));
            engine.Remove(Id(1), Id(100), 1000, ""); engine.QueueAdd(Id(2), "Movie", Id(101), 1001, ""); await engine.Advance(1002);
            await engine.Advance(1600, removals: true); engine.Acknowledge([Id(100)], 1601); journal.Compact();
        }
        using var restored = new Journal(temp.Path); using var retry = new LibraryLanes(fake, "key", new ReliabilityTests.Clock());
        var resumed = new Engine(restored, retry, "key"); await resumed.Advance(1901);
        var addition = Assert.Single(restored.State.Notices.Values); Assert.Equal("outbox", addition.Stage); Assert.True(addition.Quiet);
    }

    [Fact] public async Task UnreadyReplacementInAnotherLibraryPreservesQuietRemovalHint()
    {
        using var temp = new TempDirectory(); using var journal = new Journal(temp.Path);
        var fake = new FakeCompat { Refreshed = false }; fake.Add(1); fake.Add(2); using var lanes = new LibraryLanes(fake, "key", new ReliabilityTests.Clock());
        var engine = new Engine(journal, lanes, "key");
        engine.Index(fake.Describe(fake.Get(Id(1))!, 0, 0)); engine.Remove(Id(1), Id(100), 1000, ""); fake.Folders = [Id(9)];
        engine.QueueAdd(Id(2), "Movie", Id(101), 1001, ""); await engine.Advance(1002); await engine.Advance(1600, removals: true);
        Assert.Contains(journal.State.Notices.Values, n => n.Op == "rm" && n.Stage == "outbox");
        Assert.Contains(journal.State.Notices.Values, n => n.Op == "add" && n.Stage == "pendingAdd");
    }
    [Fact] public async Task MoveBetweenLibrariesPreservesQuietMembershipHints()
    {
        using var temp = new TempDirectory(); using var journal = new Journal(temp.Path);
        var fake = new FakeCompat(); fake.Add(1); using var lanes = new LibraryLanes(fake, "key", new ReliabilityTests.Clock());
        var engine = new Engine(journal, lanes, "key");
        engine.Index(fake.Describe(fake.Get(Id(1))!, 0, 0)); engine.Remove(Id(1), Id(100), 1000, "");
        fake.Folders = [Id(9)]; engine.QueueAdd(Id(1), "Movie", Id(101), 1001, ""); await engine.Advance(1002); await engine.Advance(1600, removals: true);
        Assert.Equal(2, journal.State.Notices.Count); Assert.All(journal.State.Notices.Values, n => Assert.True(n.Quiet));
        Assert.Contains(journal.State.Notices.Values, n => n.Op == "rm" && n.Stage == "outbox" && n.Folders.SequenceEqual(new[] { Id(8) }));
    }
    [Fact] public async Task MoreThanTwoHundredRemovalsProduceOneBulkPerLibraryAndRecoverAtomically()
    {
        using var temp = new TempDirectory();
        using (var journal = new Journal(temp.Path))
        {
            var fake = new FakeCompat(); using var lanes = new LibraryLanes(fake, "key", new ReliabilityTests.Clock());
        var engine = new Engine(journal, lanes, "key");
            foreach (int i in Enumerable.Range(1, 250)) engine.Put(Event(i) with { Id = Id(1000 + i), Op = "rm", Stage = "pendingRemove", Folders = [Id(8), Id(9)], QueuedAt = 1000 });
            await engine.Advance(1600, removals: true);
            Assert.Equal(2, journal.State.Notices.Count);
            Assert.All(journal.State.Notices.Values, n => { Assert.Equal("rmbulk", n.Op); Assert.Equal(250, n.Count); }); journal.Compact();
        }
        using var restored = new Journal(temp.Path); Assert.Equal(2, restored.State.Notices.Count); Assert.All(restored.State.Notices.Values, n => Assert.Equal(250, n.Count));
    }
    [Fact] public async Task ExactlyTwoHundredDoNotBulk()
    {
        using var temp = new TempDirectory(); using var journal = new Journal(temp.Path);
        using var lanes = new LibraryLanes(new FakeCompat(), "key", new ReliabilityTests.Clock());
        var engine = new Engine(journal, lanes, "key");
        for (int i = 1; i <= 200; i++)
            engine.Put(Event(i) with { Op = "rm", Stage = "pendingRemove", Folders = [Id(8)], QueuedAt = 1000 });
        await engine.Advance(1600, removals: true);
        Assert.Equal(200, journal.State.Notices.Count);
        Assert.All(journal.State.Notices.Values, n => { Assert.Equal("rm", n.Op); Assert.Equal("outbox", n.Stage); });
    }
    [Fact] public async Task RetryReevaluatesAudienceWithoutChangingEventId()
    {
        using var temp = new TempDirectory(); using var journal = new Journal(temp.Path);
        var fake = new FakeCompat(); fake.Add(101); using var lanes = new LibraryLanes(fake, "key", new ReliabilityTests.Clock());
        var engine = new Engine(journal, lanes, "key"); var original = Event() with { QueuedAt = 2000 }; engine.Put(original);
        var fresh = (await engine.Submit(lanes, original, 2000))!; Assert.Equal(2000, fresh.At); Assert.Equal(Id(1), fresh.EventId); Assert.NotEmpty(fresh.Audience);
        fake.HasAudience = false; Assert.Null(await engine.Submit(lanes, fresh, 3300)); Assert.True(journal.State.Notices.ContainsKey(Id(1)));
        Assert.Null(await engine.Submit(lanes, fresh, 4000)); Assert.Empty(journal.State.Notices);
    }
    [Fact] public async Task IndexCapStopsNewIndexEntriesAndRetainsLiveAdds()
    {
        using var temp = new TempDirectory(); using var journal = new Journal(temp.Path); var fake = new FakeCompat();
        foreach (int i in Enumerable.Range(1, State.IndexCapacity)) journal.State.Apply(new() { Kind = "title", Title = new(Id(i), "Movie", [Id(8)], null, 1, 0) });
        fake.Add(State.IndexCapacity + 1); using var lanes = new LibraryLanes(fake, "key", new ReliabilityTests.Clock());
        var engine = new Engine(journal, lanes, "key");
        engine.QueueAdd(Id(State.IndexCapacity + 1), "Movie", Id(999999), 100, ""); await engine.Advance(200);
        Assert.Equal(State.IndexCapacity, journal.State.Index.Count); Assert.True(journal.State.Health.IndexFull); Assert.Single(journal.State.Notices);
        Assert.Equal("outbox", Assert.Single(journal.State.Notices.Values).Stage);
    }
    [Fact] public async Task OldOutboxOccurrenceCannotHideRecoveredReadditionAndPendingRetirementIsAtomic()
    {
        using var temp = new TempDirectory(); var fake = new FakeCompat(); fake.Add(1);
        using (var journal = new Journal(temp.Path))
        {
            using var lanes = new LibraryLanes(fake, "key", new ReliabilityTests.Clock());
            var engine = new Engine(journal, lanes, "key"); engine.QueueAdd(Id(1), "Movie", Id(100), 100, ""); await engine.Advance(101);
            engine.Remove(Id(1), Id(101), 200, "");
            Assert.DoesNotContain(Id(1), journal.State.DiscoveryKnowledge());
            engine.QueueAdd(Id(1), "Movie", Id(102), 201, "");
            engine.Remove(Id(1), Id(103), 202, ""); Assert.Equal(2, engine.Life(Id(1)));
            Assert.DoesNotContain(journal.State.Notices.Values, n => n.Stage == "pendingAdd");
        }
        using var restored = new Journal(temp.Path); Assert.Equal(2, restored.State.Lifecycles[Id(1)]);
        Assert.DoesNotContain(restored.State.Notices.Values, n => n.Stage == "pendingAdd");
    }
    [Fact] public async Task LifecycleSurvivesExpiredTombstoneAndRestart()
    {
        using var temp = new TempDirectory(); var fake = new FakeCompat(); fake.Add(1);
        using (var journal = new Journal(temp.Path))
        {
            using var lanes = new LibraryLanes(fake, "key", new ReliabilityTests.Clock());
            var engine = new Engine(journal, lanes, "key"); engine.Index(fake.Describe(fake.Get(Id(1))!, 0, 0)); engine.Remove(Id(1), Id(100), 100, "");
            engine.Sweep(86500); Assert.Empty(journal.State.Tombstones); Assert.Equal(1, engine.Life(Id(1))); journal.Compact();
        }
        using var restored = new Journal(temp.Path); using var retry = new LibraryLanes(fake, "key", new ReliabilityTests.Clock());
        var resumed = new Engine(restored, retry, "key");
        resumed.QueueAdd(Id(1), "Movie", Id(101), 90000, ""); await resumed.Advance(90001);
        Assert.Equal(1, Assert.Single(restored.State.Notices.Values).Life);
        resumed.Remove(Id(1), Id(102), 90100, ""); Assert.Equal(2, resumed.Life(Id(1)));
    }
    [Theory]
    [InlineData("pendingAdd")][InlineData("outbox")]
    public void OverflowDropsOldestWithinItsOwnQueueAndReports(string stage)
    {
        using var temp = new TempDirectory(); using var journal = new Journal(temp.Path);
        foreach (int i in Enumerable.Range(1, State.Capacity)) journal.State.Apply(new() { Kind = "notice", Notice = Event(i) with { Stage = stage, QueuedAt = i } });
        var fake = new FakeCompat(); using var lanes = new LibraryLanes(fake, "key", new ReliabilityTests.Clock());
        var engine = new Engine(journal, lanes, "key"); engine.Put(Event(99999) with { Stage = stage, QueuedAt = 99999 });
        Assert.Equal(State.Capacity, journal.State.Notices.Count); Assert.False(journal.State.Notices.ContainsKey(Id(1)));
        Assert.True(journal.State.Notices.ContainsKey(Id(99999))); Assert.Equal(1, journal.State.Health.Dropped);
    }
    [Fact] public void BaselineBatchesAndUpdatedFolderMappingSurviveCompactSnapshot()
    {
        using var temp = new TempDirectory(); var fake = new FakeCompat();
        foreach (int i in Enumerable.Range(1, 10001)) fake.Add(i);
        using (var journal = new Journal(temp.Path))
        {
            using var lanes = new LibraryLanes(fake, "key", new ReliabilityTests.Clock());
            var engine = new Engine(journal, lanes, "key"); engine.IndexMany(fake.Items.Values.Select(i => fake.Describe(i, 0, 0)), journal.State.Seq);
            Assert.Equal(10001, journal.State.Index.Count); Assert.InRange(journal.State.Seq, 1, 101);
            fake.Folders = [Id(9)]; engine.Index(fake.Describe(fake.Get(Id(1))!, 0, 0)); journal.Compact();
            Assert.InRange(new FileInfo(System.IO.Path.Combine(temp.Path, "snapshot.bin")).Length, 1, 10001L * 104 + 1024);
        }
        using var restored = new Journal(temp.Path); Assert.Equal(10001, restored.State.Index.Count); Assert.Equal(new[] { Id(9) }, restored.State.Index[Id(1)].Folders);
    }
    [Fact] public void DirtyPassCannotReinsertNewerTombstone()
    {
        using var temp = new TempDirectory(); using var journal = new Journal(temp.Path); var fake = new FakeCompat(); fake.Add(1);
        using var lanes = new LibraryLanes(fake, "key", new ReliabilityTests.Clock());
        var engine = new Engine(journal, lanes, "key"); engine.Index(fake.Describe(fake.Get(Id(1))!, 0, 0)); long start = journal.State.Seq;
        engine.Remove(Id(1), Id(100), 100, ""); engine.Index(fake.Describe(fake.Get(Id(1))!, 0, 0), start); Assert.Empty(journal.State.Index);
        engine.Index(fake.Describe(fake.Get(Id(1))!, 0, 0)); Assert.Single(journal.State.Index);
    }
}
