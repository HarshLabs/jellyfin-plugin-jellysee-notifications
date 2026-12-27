using System.Text.Json;
using Jellyfin.Plugin.JellySeeNotifications.Core;
using MediaBrowser.Controller.Entities;
using Xunit;
using static Jellyfin.Plugin.JellySeeNotifications.Tests.ProtocolTests;

namespace Jellyfin.Plugin.JellySeeNotifications.Tests;

public sealed partial class ReliabilityTests
{
    [Fact] public async Task EmptyHandoffDoesNotSpinOnTheLiveLane()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds(), outbox: true);
        var fake = new CompatFake { AudienceAllowed = false, Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => fake.AudienceCalls > 0);
            await Tick(clock, 20);
            Assert.Equal(1, fake.AudienceCalls);
            await AdvanceTo(clock, h, clock.GetTimestamp(), 660);
            Assert.Null(h.Service.Snapshot.OldestReadyStamp);
            Assert.Equal("healthy", h.Service.Health().Health);
            Assert.Empty(SentEvents(h));
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task EmptyAccessRetriesWithinAMinute()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        var fake = new CompatFake { AudienceAllowed = false, Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            fake.Add(2); h.EmitAdd(2);
            await Pump(clock, () => fake.AudienceCalls != 0);
            await Tick(clock, 4);
            fake.AudienceAllowed = true;
            await Tick(clock, 60);
            Assert.Single(SentEvents(h));
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Theory] [InlineData("policy")] [InlineData("library")] [InlineData("item")]
    public async Task RevocationDuringBatchWindowRechecksGrant(string change)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            fake.Add(2); h.EmitAdd(2);
            for (int i = 0; i < 120 && h.Service.Snapshot.OutboxDepth == 0; i++) await AdvanceClock(clock, TimeSpan.FromMilliseconds(25));
            Assert.Equal(1, h.Service.Snapshot.OutboxDepth);
            fake.AudienceAllowed = false;
            if (change == "item") h.EmitUpdate(2);
            if (change == "library")
            {
                fake.Libraries = [FixtureLibrary(0) with { Enabled = false }];
                h.Updated!.Invoke(h, new() { Item = new CollectionFolder { Id = Guid.Parse(Id(8)) } });
            }
            await Tick(clock);
            Assert.Empty(SentEvents(h));
            Assert.True(fake.AudienceCalls >= 2);
            fake.AudienceAllowed = true;
            await Tick(clock, 60);
            Assert.Single(SentEvents(h));
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task NewViewerAlwaysHasABitmapPosition(bool delayed)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            await Tick(clock, 3);
            string[] both = [UserHash, "abababababababab"];
            fake.AllowedHashes = both;
            if (!delayed) fake.UserTable = both;
            fake.Add(2); h.EmitAdd(2);
            await Tick(clock, 10);
            if (delayed) { Assert.Empty(SentEvents(h)); fake.UserTable = both; }
            await Pump(clock, () => SentEvents(h).Any());
            using var json = JsonDocument.Parse(Assert.Single(h.Posts, p => p.Route == "events").Body);
            Assert.Equal(16, json.RootElement.GetProperty("users").GetBytesFromBase64().Length);
            Assert.Equal(3, Assert.Single(SentEvents(h)).GetProperty("a").GetBytesFromBase64()[0]);
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task FiftyFailedRemovalRefreshesLetNewAdditionThrough()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        long now = clock.GetUtcNow().ToUnixTimeSeconds();
        Seed(temp.Path, now);
        using (var j = new Journal(temp.Path, Path.GetDirectoryName(temp.Path)!, default, TimeSpan.FromSeconds(3), versioned: true))
            j.Commit(Enumerable.Range(1, 50).Select(i => new Change { Kind = "notice",
                Notice = Event(100 + i) with { Op = "rm", Folders = [Id(8)], QueuedAt = now - 1300,
                    At = now - 1300, Audience = [UserHash], SetupHash = Identity.Hash("fixture") } }).ToArray());
        var fake = new CompatFake { Failure = "folders", Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            fake.Add(2); h.EmitAdd(2);
            await Tick(clock, 45);
            Assert.Equal(Id(2), Assert.Single(SentEvents(h)).GetProperty("id").GetString());
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task UnrelatedUpdatesCannotStarveHandoff()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            fake.Add(2); h.EmitAdd(2);
            await Pump(clock, () => h.Service.Snapshot.OutboxDepth == 1);
            for (int i = 0; i < 30; i++) { h.EmitUpdate(1); await Tick(clock, 1); }
            Assert.Equal(Id(2), Assert.Single(SentEvents(h)).GetProperty("id").GetString());
        }
        finally { await h.Service.StopAsync(default); }
    }
}
