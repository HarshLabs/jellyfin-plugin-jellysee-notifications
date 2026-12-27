using System.Net;
using Jellyfin.Plugin.JellySeeNotifications.Core;
using Xunit;
using static Jellyfin.Plugin.JellySeeNotifications.Tests.ProtocolTests;

namespace Jellyfin.Plugin.JellySeeNotifications.Tests;

public sealed partial class ReliabilityTests
{
    [Fact] public async Task UnknownRecoveryAccessCannotBeAcknowledgedAsEmpty()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        long now = clock.GetUtcNow().ToUnixTimeSeconds();
        Seed(temp.Path, now, binding: true);
        string setup = Identity.Hash("fixture");
        using (var j = new Journal(temp.Path, Path.GetDirectoryName(temp.Path)!, default, TimeSpan.FromSeconds(3), versioned: true))
            j.Commit(new Change { Kind = "recovery", Recovery = new(Id(5), setup, now, true, Complete: true) },
                new() { Kind = "recoveryItem", RecoveryItem = new(Id(2), Id(5), setup) });
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)], Failure = "audience", CensusIds = [Guid.Parse(Id(1))] };
        fake.Add(1); fake.Add(2);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => fake.LookupFailures > 0);
            await Tick(clock);
            Assert.Empty(SentEvents(h));
            fake.Failure = null;
            await Pump(clock, () => SentEvents(h).Any());
            Assert.Equal(new byte[] { 1 }, Assert.Single(SentEvents(h)).GetProperty("a").GetBytesFromBase64());
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task LargeSummaryRetryChecksAllEvidenceOnceForBothProfiles()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        long now = clock.GetUtcNow().ToUnixTimeSeconds();
        Seed(temp.Path, now, binding: true);
        string setup = Identity.Hash("fixture");
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)], AudienceAllowed = false, CensusIds = [Guid.Parse(Id(1))] };
        using (var j = new Journal(temp.Path, Path.GetDirectoryName(temp.Path)!, default, TimeSpan.FromSeconds(3), versioned: true))
        {
            j.Commit(new Change { Kind = "binding", Binding = new(Id(998), "second", UserHash, setup) },
                new() { Kind = "recovery", Recovery = new(Id(5), setup, now, true, Complete: true) });
            j.Commit(Enumerable.Range(1, 101).Select(i => new Change { Kind = "recoveryItem", RecoveryItem = new(Id(i), Id(5), setup) }).ToArray());
        }
        for (int i = 1; i <= 101; i++) fake.Add(i);
        int calls = 0;
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake,
            send: (r, _) =>
            {
                if (r.RequestUri!.Segments[^1] == "events" && calls++ == 0)
                {
                    fake.AudienceAllowed = true;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                }
                return Task.FromResult(ApprovalResponse(r));
            });
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => SentEvents(h).Count() >= 4);
            var sent = SentEvents(h).ToArray();
            Assert.All(sent.Take(2), n => Assert.Equal(0, n.GetProperty("a").GetBytesFromBase64()[0]));
            Assert.All(sent.Skip(2), n => Assert.Equal(1, n.GetProperty("a").GetBytesFromBase64()[0]));
            Assert.InRange(fake.AudienceCalls, 202, 205);
        }
        finally { await h.Service.StopAsync(default); }
    }

    private static Notice RecoveryAdd(int id, long at) => Event(100 + id) with
        { Id = Id(id), Origin = "recovery", SetupHash = Setup, QueuedAt = at, At = at };

    [Fact] public void OldUnboundEvidenceCannotQualifyANewBinding()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path);
        using var lanes = new LibraryLanes(new CompatFake(), "key", new Clock());
        var e = new Engine(j, lanes, "key");
        var n = RecoveryAdd(1, 1001); e.Put(n); e.Freshen(n, 1002);
        e.AdvanceRecovery(Setup, 1003, true);
        e.Sweep(90000); Bound(j); e.AdvanceRecovery(Setup, 90001, true);
        Assert.Empty(j.State.RecoveryItems);
        Assert.Empty(j.State.Notices);
    }

    [Fact] public void LaterOutageIncludesNewProfileWhileFirstSummaryIsQueued()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path);
        using var lanes = new LibraryLanes(new CompatFake(), "key", new Clock());
        var e = new Engine(j, lanes, "key"); Bound(j);
        var one = RecoveryAdd(1, 1001); e.Put(one); e.Freshen(one, 1002); e.AdvanceRecovery(Setup, 1003, true);
        var original = Assert.Single(j.State.Notices.Values);
        j.Commit(new Change { Kind = "binding", Binding = new(Id(998), "new", UserHash, Setup) });
        var two = RecoveryAdd(2, 5000); e.Put(two); e.Freshen(two, 5001); e.AdvanceRecovery(Setup, 5002, true);
        var added = Assert.Single(j.State.Notices.Values, n => n.Profile == "new");
        Assert.NotEqual(original.OutageId, added.OutageId);
        Assert.Equal(3, j.State.Notices.Count);
        Assert.Equal(2, j.State.RecoveryItems.Count);
        e.Acknowledge([original.EventId], 5003); e.Sweep(5004);
        Assert.Equal(added.OutageId, Assert.Single(j.State.RecoveryItems.Values).OutageId);
    }

    [Fact] public void ExpiredSummaryRearmsOnlyUnacknowledgedProfileThenExpires()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path);
        using var lanes = new LibraryLanes(new CompatFake(), "key", new Clock());
        var e = new Engine(j, lanes, "key"); Bound(j);
        j.Commit(new Change { Kind = "binding", Binding = new(Id(998), "new", UserHash, Setup) });
        var work = RecoveryAdd(1, 1000); e.Put(work); e.Freshen(work, 1001); e.AdvanceRecovery(Setup, 1002, true);
        var original = j.State.Notices.Values.First();
        e.Acknowledge([j.State.Notices.Values.Last().EventId], 1003);
        e.Sweep(88000); e.AdvanceRecovery(Setup, 88001, true);
        var retry = Assert.Single(j.State.Notices.Values);
        Assert.Equal(original.EventId, retry.EventId);
        Assert.Equal(original.OutageStart, retry.OutageStart);
        Assert.False(Rules.Expired(retry, 88001));
        e.Sweep(200000);
        Assert.Empty(j.State.Notices); Assert.Empty(j.State.RecoveryItems);
    }

    [Fact] public async Task LongSummaryRechecksEarlyPositiveBeforeSending()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path);
        var fake = new CompatFake(); fake.Add(1); fake.Add(2);
        var clock = new Clock(); using var lanes = new LibraryLanes(fake, "key", clock);
        var e = new Engine(j, lanes, "key"); Bound(j);
        foreach (int id in new[] { 1, 2 }) { var work = RecoveryAdd(id, 1000); e.Put(work); e.Freshen(work, 1001); }
        e.AdvanceRecovery(Setup, 1002, true);
        var summary = Assert.Single(j.State.Notices.Values);
        Assert.Throws<LibraryPendingException>(() => lanes.RecoveryAccess(Id(1), 1003));
        await Until(() => fake.AudienceCalls == 1);
        int left = 1; e.BudgetAvailable = () => left-- > 0;
        Assert.Throws<LibraryPendingException>(() => e.Freshen(summary, 1003));
        clock.Advance(TimeSpan.FromSeconds(1201)); fake.Items.TryRemove(Id(2), out _);
        e.BudgetAvailable = () => true;
        Notice? result = null;
        await Poll(() => result = e.Freshen(summary, 2204));
        Assert.Equal(new[] { UserHash }, result!.Audience);
        Assert.Equal(2204, result.At);
    }

    [Fact] public async Task ExpiredBacklogSealsOnceAcrossWireBatches()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        long now = clock.GetUtcNow().ToUnixTimeSeconds();
        Seed(temp.Path, now, binding: true);
        using (var j = new Journal(temp.Path, Path.GetDirectoryName(temp.Path), default, TimeSpan.FromSeconds(5), versioned: true))
            j.Commit(Enumerable.Range(1, 51).Select(i => new Change { Kind = "notice", Notice = Event(i) with
                { Id = Id(i), SetupHash = Identity.Hash("fixture"), FirstSeenAt = now - 2000, QueuedAt = now - 2000 } }).ToArray());
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)], CensusIds = [Guid.Parse(Id(1))] };
        for (int i = 1; i <= 51; i++) fake.Add(i);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => SentEvents(h).Any() && h.Service.Snapshot.OutboxDepth == 0);
            await Tick(clock);
            Assert.Equal("summary", Assert.Single(SentEvents(h)).GetProperty("op").GetString());
            Assert.Equal(51, fake.AudienceCalls);
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task LostWitnessRechecksRemainingEvidence()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        long now = clock.GetUtcNow().ToUnixTimeSeconds();
        Seed(temp.Path, now, binding: true);
        string setup = Identity.Hash("fixture");
        using (var j = new Journal(temp.Path, Path.GetDirectoryName(temp.Path), default, TimeSpan.FromSeconds(5), versioned: true))
        {
            j.Commit(new Change { Kind = "recovery", Recovery = new(Id(5), setup, now, true, Complete: true) });
            j.Commit(Enumerable.Range(1, 101).Select(i => new Change { Kind = "recoveryItem", RecoveryItem = new(Id(i), Id(5), setup) }).ToArray());
        }
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)], CensusIds = [Guid.Parse(Id(1))] };
        for (int i = 1; i <= 101; i++) fake.Add(i);
        fake.OnGet = id => { if (fake.AudienceCalls == 101) { fake.OnGet = null; fake.Items.TryRemove(id, out _); } };
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => SentEvents(h).Any());
            Assert.Equal(1, Assert.Single(SentEvents(h)).GetProperty("a").GetBytesFromBase64()[0]);
        }
        finally { await h.Service.StopAsync(default); }
    }
}
