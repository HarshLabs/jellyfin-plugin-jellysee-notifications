using Jellyfin.Plugin.JellySeeNotifications.Core;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Xunit;
using static Jellyfin.Plugin.JellySeeNotifications.Tests.ProtocolTests;

namespace Jellyfin.Plugin.JellySeeNotifications.Tests;

public sealed partial class ReliabilityTests
{
    [Fact] public async Task UnresolvedPhysicalFoldersCannotProveEmptyMembership()
    {
        var folder = new CollectionFolder { Id = Guid.ParseExact(Id(8), "N"), PhysicalFolderIds = [] };
        var manager = Stub.Create<ILibraryManager>((method, _) => method.Name == "GetItemById" ? folder : Array.Empty<Guid>());
        var compat = new JellyfinCompat(manager, Stub.Create<IUserManager>((_, _) => null), null!);
        using var lanes = new LibraryLanes(compat, "fixture", new Clock());
        await Assert.ThrowsAsync<IOException>(() => Poll(() => lanes.Ids(Id(8))));
        folder.PhysicalFolderIds = [Guid.NewGuid()];
        await Poll(() => Assert.Empty(lanes.Ids(Id(8))));
    }

    [Fact] public async Task InventoryFailureBreaksEmptyConfirmation()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] };
        fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            fake.Libraries = [];
            async Task NextPoll(bool fail)
            {
                int count = fake.Polls; fake.FailInventory = fail;
                clock.Advance(TimeSpan.FromSeconds(121));
                await Pump(clock, () => fake.Polls > count);
                for (int i = 0; i < 10; i++) { clock.Advance(TimeSpan.FromSeconds(1)); await Task.Delay(5); }
            }
            await NextPoll(false);
            await NextPoll(true);
            await NextPoll(false);
            Assert.Equal(1, h.Service.Snapshot.IndexCount);
            await NextPoll(false);
            await Pump(clock, () => h.Service.Snapshot.IndexCount == 0);
        }
        finally { await h.Service.StopAsync(default); }
    }

    private static async Task Tick(Clock clock, int seconds = 15)
    {
        for (int i = 0; i < seconds; i++) { clock.Advance(TimeSpan.FromSeconds(1)); await Task.Delay(5); }
    }

    [Fact] public async Task PlaylistAndCollectionEditsNeverRequestComparisons()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] };
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            int before = fake.Queries.Count;
            h.Updated!(h, new() { Item = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid() } });
            h.EmitRemove(new MediaBrowser.Controller.Entities.Movies.BoxSet { Id = Guid.NewGuid() });
            await Tick(clock);
            Assert.Equal(before, fake.Queries.Count);
            h.Updated!(h, new() { Item = new CollectionFolder { Id = Guid.ParseExact(Id(8), "N") } });
            await Pump(clock, () => fake.Queries.Count > before);
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task RemovedContainerOnlyChecksAffectedLibraryOnTen(bool series)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0), new(Identity.Hash("other"), Id(9), [], true, true)],
            Roots = [new(Id(8), "/media/one"), new(Id(9), "/media/two")] };
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Count == 2);
            fake.Queries.Clear();
            Folder item = series ? new MediaBrowser.Controller.Entities.TV.Series() : new MediaBrowser.Controller.Entities.TV.Season();
            item.Id = Guid.NewGuid(); item.Path = "/media/two/show/season";
            h.EmitRemove(item);
            await Tick(clock, 25);
#if NET9_0
            Assert.Equal(new[] { Id(9) }, fake.Queries.ToArray());
#else
            Assert.Empty(fake.Queries);
#endif
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task UpdateStormKeepsLiveAddAndRemoveAndReadsOnce()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0) with { BaselineComplete = false }] };
        fake.Add(1); fake.Add(2);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            await Tick(clock, 3);
            fake.Reads.Clear();
            fake.Add(3); h.EmitAdd(3); h.EmitRemove(fake.Items[Id(2)]);
            for (int i = 0; i < State.Capacity + 5; i++) h.EmitUpdate(1);
            Assert.Contains(Id(8), h.Service.CoveredLibraries);
            await Pump(clock, () => SentEvents(h).Any(e => e.GetProperty("op").GetString() == "add"));
            await Tick(clock);
            Assert.Single(fake.Reads, id => id == Id(1));
            clock.Advance(TimeSpan.FromSeconds(601));
            await Pump(clock, () => SentEvents(h).Any(e => e.GetProperty("op").GetString() == "rm"));
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task FailedUpdateReleasesItsSignalId()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0) with { BaselineComplete = false }] };
        fake.Add(1); fake.Add(2);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            fake.Failure = "metadata"; h.EmitUpdate(2);
            await Pump(clock, () => fake.FailedId != null);
            await Tick(clock);
            fake.Reads.Clear(); h.EmitUpdate(1);
            await Pump(clock, () => fake.Reads.Contains(Id(1)));
            await Tick(clock);
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            Assert.False(fake.FailedId!.TryGetTarget(out _));
            fake.Failure = null; h.EmitUpdate(2);
            await Pump(clock, () => fake.Reads.Contains(Id(2)));
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task QuarterHourComparesIdsAndRenewsCoverageWithoutRereadingKnownTitles()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0) with { BaselineComplete = false }] };
        for (int i = 1; i <= 24; i++) fake.Add(i);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            fake.Reads.Clear();
            for (int pass = 1; pass <= 2; pass++)
            {
                clock.Advance(TimeSpan.FromMinutes(16));
                await Pump(clock, () => fake.Queries.Count > pass);
                await Tick(clock, 35);
                Assert.Empty(fake.Reads);
            }
            fake.Add(25);
            clock.Advance(TimeSpan.FromMinutes(16));
            await Pump(clock, () => SentEvents(h).Any(e => e.GetProperty("op").GetString() == "add"));
            Assert.Equal(new[] { Id(25) }, fake.Reads.ToArray());
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task BaselineBatchesLaneCallsAndDurableWrites()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0) with { BaselineComplete = false }] };
        for (int i = 1; i <= 300; i++) fake.Add(i);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            Assert.Equal(300, fake.Reads.Count);
        }
        finally { await h.Service.StopAsync(default); }
        using var j = new Journal(temp.Path, Path.GetDirectoryName(temp.Path)!, default, TimeSpan.FromSeconds(3), versioned: true);
        Assert.Equal(300, j.State.Index.Count);
        Assert.InRange(j.State.Seq, 1, 12);
        Assert.InRange(clock.GetTimestamp() / clock.TimestampFrequency, 0, 80);
    }

    [Fact] public async Task DailyAuditSpreadsRepairsAndLetsLiveWorkPass()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); using var release = new ManualResetEventSlim();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0) with { BaselineComplete = false }] };
        for (int i = 1; i <= 24; i++) fake.Add(i);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            fake.Reads.Clear(); fake.Digest = "aaaaaaaaaaaaaaaa";
            clock.Advance(TimeSpan.FromHours(12)); await Tick(clock, 45);
            Assert.Equal(12, fake.Reads.Count);
            fake.BlockOp = "get"; fake.BlockedId = Id(13); fake.Block = release;
            clock.Advance(TimeSpan.FromHours(1)); await Pump(clock, () => fake.Entered != 0);
            fake.Digest = null; fake.Add(25); h.EmitAdd(25);
            await Pump(clock, () => SentEvents(h).Any(e => e.GetProperty("op").GetString() == "add"));
            fake.Digest = "aaaaaaaaaaaaaaaa"; release.Set(); await Tick(clock);
            clock.Advance(TimeSpan.FromHours(11)); await Tick(clock, 45);
            Assert.Equal(24, fake.Reads.Count(id => id != Id(25)));
        }
        finally { release.Set(); await h.Service.StopAsync(default); }
        using var j = new Journal(temp.Path, Path.GetDirectoryName(temp.Path)!, default, TimeSpan.FromSeconds(3), versioned: true);
        Assert.All(j.State.Index.Values.Where(i => i.Id != Id(25)), item => Assert.Equal(fake.Digest, item.ProviderDigest));
    }
}
