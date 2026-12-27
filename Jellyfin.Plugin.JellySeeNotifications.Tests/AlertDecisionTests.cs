using Jellyfin.Plugin.JellySeeNotifications.Core;
using Xunit;
using static Jellyfin.Plugin.JellySeeNotifications.Tests.ProtocolTests;

namespace Jellyfin.Plugin.JellySeeNotifications.Tests;

public sealed partial class ReliabilityTests
{
    private static Title MovieTitle(int i) => new(Id(i), "Movie", [Id(8)], UserHash, 0, 0);

    [Fact] public async Task FinalDeletionCannotMatchItsOwnAcknowledgedAddition()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path);
        var fake = new CompatFake { Digest = UserHash }; fake.Add(1);
        using var lanes = new LibraryLanes(fake, "key", new Clock());
        var e = new Engine(j, lanes, "key");
        e.QueueAdd(Id(1), "Movie", Id(101), 1000, Setup);
        await Until(() => { e.AdvanceAdds(1001, Assert.Fail); return j.State.Notices[Id(101)].Stage == "outbox"; });
        e.Acknowledge([Id(101)], 1002);
        e.Remove(Id(1), Id(102), 1100, Setup);
        await Until(() => { e.AdvanceRemovals(1700, Assert.Fail); return j.State.Notices[Id(102)].Stage == "outbox"; });
        Assert.False(j.State.Notices[Id(102)].Quiet);
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task MoveConsumesBothFingerprintsOnce(bool extraRemoval)
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path);
        var fake = new CompatFake { Digest = UserHash, ReadyValue = false }; fake.Add(2); fake.Add(3);
        using var lanes = new LibraryLanes(fake, "key", new Clock());
        var e = new Engine(j, lanes, "key");
        e.Index(MovieTitle(1)); e.Remove(Id(1), Id(101), 1000, Setup);
        e.QueueAdd(Id(2), "Movie", Id(102), 1001, Setup);
        await Until(() => { e.AdvanceAdds(1002, Assert.Fail); return j.State.Notices[Id(102)].Quiet; });
        if (extraRemoval)
        {
            e.Index(MovieTitle(3)); e.Remove(Id(3), Id(103), 1003, Setup);
            e.AdvanceRemovals(1004, Assert.Fail);
        }
        else
        {
            e.QueueAdd(Id(3), "Movie", Id(103), 1003, Setup);
            await Until(() => { e.AdvanceAdds(1004, Assert.Fail); return j.State.Additions.ContainsKey(Id(3)); });
        }
        Assert.False(j.State.Notices[Id(103)].Quiet);
    }

    [Fact] public async Task WaitingMoveDoesNotRewritePair()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path);
        var fake = new CompatFake { Digest = UserHash, ReadyValue = false }; fake.Add(2);
        using var lanes = new LibraryLanes(fake, "key", new Clock());
        var e = new Engine(j, lanes, "key");
        e.Index(MovieTitle(1)); e.Remove(Id(1), Id(101), 1000, Setup);
        e.QueueAdd(Id(2), "Movie", Id(102), 1001, Setup);
        await Until(() => { e.AdvanceAdds(1002, Assert.Fail); return j.State.Notices[Id(102)].Quiet; });
        long seq = j.State.Seq;
        e.AdvanceAdds(1012, Assert.Fail);
        Assert.Equal(seq, j.State.Seq);
    }

    [Fact] public async Task StaggeredBulkKeepsEveryMemberUntilNewestHoldEnds()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path);
        using var lanes = new LibraryLanes(new CompatFake(), "key", new Clock());
        var e = new Engine(j, lanes, "key");
        for (int i = 1; i <= 201; i++)
        {
            e.Index(MovieTitle(i));
            e.Remove(Id(i), Id(1000 + i), i <= 100 ? 999 : i <= 200 ? 1000 : 1100, Setup);
        }
        await Poll(() => lanes.Audience(null, [Id(8)], 1601));
        e.AdvanceRemovals(1601, Assert.Fail);
        e.AdvanceRemovals(1701, Assert.Fail);
        Assert.Equal(201, Assert.Single(j.State.Notices.Values, n => n.Op == "rmbulk").Count);
        Assert.Single(j.State.Notices);
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task RemovalWaitsForRefreshOrFifteenMinutes(bool finishes)
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path);
        bool running = true;
        using var lanes = new LibraryLanes(new CompatFake(), "key", new Clock(), RefreshTasks(() => running));
        var e = new Engine(j, lanes, "key");
        e.Index(MovieTitle(1)); e.Remove(Id(1), Id(101), 1000, Setup);
        await Poll(() => lanes.Audience(null, [Id(8)], 1601));
        e.AdvanceRemovals(1601, Assert.Fail);
        Assert.Equal("pendingRemove", j.State.Notices[Id(101)].Stage);
        running = !finishes;
        e.AdvanceRemovals(finishes ? 1700 : 1900, Assert.Fail);
        Assert.Equal("outbox", j.State.Notices[Id(101)].Stage);
    }

    [Fact] public async Task RefreshCompletionReleasesHeldRemovalWithoutAnotherReadinessTick()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        bool running = false; Action? finish = null;
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake,
            tasks: RefreshTasks(() => running, callback => finish = callback));
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            running = true;
            Assert.True(fake.Items.TryRemove(Id(1), out var removed)); h.EmitRemove(removed);
            await Pump(clock, () => h.Service.Snapshot.IndexCount == 0);
            clock.Advance(TimeSpan.FromSeconds(610));
            await Tick(clock, 6);
            Assert.Empty(SentEvents(h));
            running = false; finish!();
            await Tick(clock, 12);
            Assert.Equal("rm", Assert.Single(SentEvents(h)).GetProperty("op").GetString());
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task ReadyTailGetsTimeAcrossShortReadinessSlices()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path);
        var fake = new CompatFake { ReadyValue = false };
        using var lanes = new LibraryLanes(fake, "key", new Clock());
        var e = new Engine(j, lanes, "key");
        for (int i = 1; i <= 10; i++)
        {
            fake.Add(i); e.QueueAdd(Id(i), "Movie", Id(100 + i), 1000, Setup);
            if (i == 10) fake.ReadyValue = true;
            await Poll(() => lanes.Read(Id(i), 1000, 1001));
        }
        for (int slice = 0; slice < 12; slice++)
        {
            int remaining = 2; e.BudgetAvailable = () => remaining-- > 0;
            e.AdvanceAdds(1001 + slice, Assert.Fail);
            await Task.Delay(5);
        }
        Assert.Equal("outbox", j.State.Notices[Id(110)].Stage);
    }

    [Fact] public async Task UniqueRenameDuringRemovalHoldUsesNewRoute()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var original = FixtureLibrary(0) with { Locations = [Identity.Hash("movies")], BaselineComplete = false };
        var fake = new CompatFake { Libraries = [original] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            Assert.True(fake.Items.TryRemove(Id(1), out var movie)); h.EmitRemove(movie);
            await Pump(clock, () => h.Service.Snapshot.IndexCount == 0);
            fake.Libraries = [original with { DirectoryKey = Identity.Hash("rename"), Id = Id(9) }];
            await AdvanceTo(clock, h, clock.GetTimestamp(), 660);
            var sent = Assert.Single(SentEvents(h), x => x.GetProperty("op").GetString() == "rm");
            Assert.Equal(Id(9), sent.GetProperty("f")[0].GetString());
        }
        finally { await h.Service.StopAsync(default); }
    }
}
