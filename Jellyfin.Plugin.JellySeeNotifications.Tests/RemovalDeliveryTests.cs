using System.Text.Json;
using Jellyfin.Plugin.JellySeeNotifications.Core;
using Xunit;
using static Jellyfin.Plugin.JellySeeNotifications.Tests.ProtocolTests;

namespace Jellyfin.Plugin.JellySeeNotifications.Tests;

public sealed partial class ReliabilityTests
{
    [Theory, InlineData(1), InlineData(201)]
    public async Task LongScanStillSendsAudibleDeletion(int count)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] };
        using (var j = new Journal(temp.Path))
        {
            j.Commit(new Change { Kind = "library", Library = FixtureLibrary(0) });
            for (int i = 1; i <= count; i++)
            {
                fake.Add(i);
                j.State.Apply(new() { Kind = "title", Title = MovieTitle(i) });
            }
            j.Compact();
        }
        long received = 0;
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake,
            tasks: RefreshTasks(() => true), send: (r, _) =>
            {
                if (r.RequestUri!.Segments[^1] == "events") received = clock.GetUtcNow().ToUnixTimeSeconds();
                return Task.FromResult(ApprovalResponse(r));
            });
        await h.Service.StartAsync(default);
        try
        {
            await h.StepUntil(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            long start = clock.GetTimestamp();
            for (int i = 1; i <= count; i++)
            {
                if (i is 101 or 201)
                {
                    await h.StepUntil(clock, () => h.Service.Snapshot.PendingCount == i - 1);
                    await h.Step(clock, TimeSpan.FromSeconds(i == 101 ? 300 : 600) - clock.GetElapsedTime(start));
                }
                Assert.True(fake.Items.TryRemove(Id(i), out var item)); h.EmitRemove(item);
            }
            while (clock.GetElapsedTime(start).TotalSeconds < 2400) await h.Step(clock, TimeSpan.FromSeconds(10));
            var sent = Assert.Single(SentEvents(h));
            Assert.Equal(count == 1 ? "rm" : "rmbulk", sent.GetProperty("op").GetString());
            if (count > 1) Assert.Equal(count, sent.GetProperty("count").GetInt32());
            Assert.Equal("live", sent.GetProperty("origin").GetString());
            Assert.False(sent.TryGetProperty("quiet", out var quiet) && quiet.GetBoolean());
            Assert.Equal(1, sent.GetProperty("a").GetBytesFromBase64()[0]);
            Assert.InRange(received - sent.GetProperty("firstSeenAt").GetInt64(), 601, 1740);
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task RestoreAtMinuteTwelveCancelsHeldRemoval()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path);
        var fake = new CompatFake(); fake.Add(1);
        bool running = true;
        using var lanes = new LibraryLanes(fake, "key", new Clock(), RefreshTasks(() => running));
        var e = new Engine(j, lanes, "key");
        e.Index(MovieTitle(1)); e.Remove(Id(1), Id(101), 1000, Setup);
        e.AdvanceRemovals(1660, Assert.Fail);
        e.QueueAdd(Id(1), "Movie", Id(102), 1720, Setup);
        running = false;
        e.AdvanceRemovals(1840, Assert.Fail);
        await Until(() => { e.AdvanceAdds(1841, Assert.Fail); return j.State.Index.ContainsKey(Id(1)); });
        Assert.DoesNotContain(j.State.Notices.Values, n => n.Op == "rm");
    }

    [Fact] public async Task DepartedCopyCannotReplaceItsReplacement()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path);
        var fake = new CompatFake { Digest = UserHash };
        using var lanes = new LibraryLanes(fake, "key", new Clock());
        var e = new Engine(j, lanes, "key");
        for (int i = 1; i <= 2; i++)
        {
            fake.Add(i);
            e.QueueAdd(Id(i), "Movie", Id(100 + i), 1000 + 60 * i, Setup);
            await Until(() => { e.AdvanceAdds(1001 + 60 * i, Assert.Fail); return j.State.Notices[Id(100 + i)].Stage == "outbox"; });
            Assert.Equal(i == 2, j.State.Notices[Id(100 + i)].Quiet);
            e.Acknowledge([Id(100 + i)], 1002 + 60 * i);
            fake.Items.TryRemove(Id(i), out _);
            e.Remove(Id(i), Id(200 + i), 1010 + 60 * i, Setup);
        }
        await Until(() => { e.AdvanceRemovals(1800, Assert.Fail); return j.State.Notices[Id(202)].Stage == "outbox"; });
        Assert.True(j.State.Notices[Id(201)].Quiet);
        Assert.False(j.State.Notices[Id(202)].Quiet);
    }

    [Fact] public async Task TwoFailedRemovalsInOneFolderCountAsLookupFailure()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path);
        using var lanes = new LibraryLanes(new CompatFake { Failure = "folders" }, "key", new Clock());
        var e = new Engine(j, lanes, "key");
        for (int i = 1; i <= 2; i++) { e.Index(MovieTitle(i)); e.Remove(Id(i), Id(100 + i), 1000, Setup); }
        int errors = 0;
        await Until(() => { e.AdvanceRemovals(1700, _ => errors++); return e.EvaluationFailure != null; });
        Assert.True(errors >= 2);
    }

    [Fact] public async Task ComparisonRestoreCancelsPendingRemovalWithoutCallback()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path);
        using var lanes = new LibraryLanes(new CompatFake(), "key", new Clock(), RefreshTasks(() => true));
        var e = new Engine(j, lanes, "key");
        e.Index(MovieTitle(1)); e.Remove(Id(1), Id(101), 1000, Setup);
        e.AdvanceRemovals(1660, Assert.Fail);
        e.IndexMany([MovieTitle(1)], j.State.Seq);
        await e.Advance(1930, removals: true);
        Assert.Empty(j.State.Notices);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task LateScanMatchCannotDistinguishEditions(bool anotherEdition)
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path);
        var fake = new CompatFake { Digest = UserHash }; fake.Add(2); fake.Add(3);
        using var lanes = new LibraryLanes(fake, "key", new Clock(), RefreshTasks(() => true));
        var e = new Engine(j, lanes, "key");
        e.Index(MovieTitle(1));
        e.QueueAdd(Id(2), "Movie", Id(102), 1000, Setup);
        if (anotherEdition) e.QueueAdd(Id(3), "Movie", Id(103), 1000, Setup);
        await e.Advance(1001);
        e.Remove(Id(1), Id(101), 1700, Setup);
        await e.Advance(1701);
        await e.Advance(1701, removals: true);
        Assert.All(j.State.Notices.Values, n => Assert.StartsWith("pending", n.Stage));
        Assert.All(j.State.Notices.Values, n => Assert.False(n.Quiet));
    }
}
