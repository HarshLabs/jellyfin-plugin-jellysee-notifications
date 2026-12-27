using Jellyfin.Plugin.JellySeeNotifications.Core;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Xunit;
using static Jellyfin.Plugin.JellySeeNotifications.Tests.ProtocolTests;

namespace Jellyfin.Plugin.JellySeeNotifications.Tests;

public sealed partial class ReliabilityTests
{
    [Fact] public async Task CachedComparisonReadCannotClearNewerLiveFailures()
    {
        using var temp = new TempDirectory(); using var journal = new Journal(temp.Path);
        using var release = new ManualResetEventSlim();
        var clock = new Clock();
        var fake = new CompatFake { Failure = "metadata", BlockOp = "get", BlockedId = Id(3), Block = release };
        fake.Add(1); fake.Add(3);
        using var lanes = new LibraryLanes(fake, "key", clock);
        var engine = new Engine(journal, lanes, "key", clock);
        string[] ids = [Id(1), Id(3)];
        try
        {
            // The first title is complete while the second still holds the comparison open.
            Assert.Throws<LibraryPendingException>(() => lanes.ReadBatch("pass", ids, 0, 2, 1500));
            await Until(() => fake.Entered != 0);
            clock.Advance(TimeSpan.FromSeconds(1));
            foreach (int number in new[] { 2, 6 })
            {
                engine.QueueAdd(Id(number), "Movie", Id(100 + number), 100, Setup);
                bool failed = false;
                await Until(() =>
                {
                    engine.AdvanceAdds(1501, _ => failed = true, Id(number));
                    return failed;
                });
            }
            Assert.Equal(clock.TimestampFrequency, engine.EvaluationFailure);
            clock.Advance(TimeSpan.FromSeconds(1));
            release.Set();
            await Poll(() => lanes.Remember(ids[0], lanes.ReadBatch("pass", ids, 0, 2, 1502)[0]));
            engine.QueueAdd(ids[0], "Movie", Id(101), 100, Setup);
            await Until(() =>
            {
                engine.AdvanceAdds(1502, Assert.Fail, ids[0]);
                return journal.State.Notices[Id(101)].Stage == "outbox";
            });
            Assert.Single(fake.Reads, id => id == ids[0]);
            Assert.Equal(clock.TimestampFrequency, engine.EvaluationFailure);
        }
        finally { release.Set(); }
    }

    [Fact] public async Task DailyRepairSuccessDoesNotClearLiveReadFailures()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0) with { BaselineComplete = false }] };
        // 144 titles make one audit read due every ten minutes.
        for (int i = 100; i < 244; i++) fake.Add(i);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            fake.Reads.Clear(); fake.Failure = "metadata";
            fake.Add(2); h.EmitAdd(2);
            fake.Add(6); h.EmitAdd(6);
            await Pump(clock, () => h.Service.Snapshot.RequiredFailureStamp != null);
            long since = h.Service.Snapshot.RequiredFailureStamp!.Value;
            await AdvanceTo(clock, h, since, 660);
            Assert.Single(fake.Reads);
            Assert.Equal(since, h.Service.Snapshot.RequiredFailureStamp);
            Assert.Equal("not", h.Service.Health().Health);
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task CancelledMetadataReadDoesNotPinRepairsOrUpdates(bool audit)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0) with { BaselineComplete = false }] };
        fake.Add(1); fake.Add(2);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            await Tick(clock);
            fake.Reads.Clear(); fake.CancelLookup = true; fake.Failure = "metadata";
            // At noon the two-title daily audit starts with title 2.
            if (audit) clock.Advance(TimeSpan.FromDays(1));
            else h.EmitUpdate(2);
            await Pump(clock, () => fake.LookupFailures > 0);
            await Tick(clock, 30);
            Assert.Equal(1, fake.LookupFailures);
            if (audit) Assert.Contains(Id(1), fake.Reads);
            Assert.Contains(Id(8), h.Service.CoveredLibraries);
            Assert.Null(h.Service.Snapshot.RequiredFailureStamp);
        }
        finally { await h.Service.StopAsync(default); }
    }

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

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task InventoryFailureBreaksEmptyConfirmation(bool cancelled)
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
                int count = fake.Polls; fake.CancelLookup = cancelled; fake.FailInventory = fail;
                clock.Advance(TimeSpan.FromSeconds(121));
                await Pump(clock, () => fake.Polls > count);
                await Tick(clock, 10);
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
            await Tick(clock);
            Assert.Equal("none", h.Service.Snapshot.ErrorCode);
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
            await Tick(clock, 3);
            fake.Reads.Clear(); fake.Digest = "aaaaaaaaaaaaaaaa";
            clock.Advance(TimeSpan.FromHours(12)); await Tick(clock, 45);
            Assert.Equal(12, fake.Reads.Count);
            fake.BlockOp = "get"; fake.BlockedId = Id(1); fake.Block = release;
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

    [Fact] public async Task LocationChangeDiscardsInFlightBaseline()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var first = FixtureLibrary(0) with { Locations = [Identity.Hash("/one")], BaselineComplete = false };
        var fake = new CompatFake { Libraries = [first], Roots = [new(Id(8), "/one")] };
        for (int i = 1; i <= 800; i++) fake.Add(i);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.Snapshot.IndexCount >= 100);
            Assert.Empty(h.Service.CoveredLibraries);
            fake.Libraries = [first with { Locations = [Identity.Hash("/one"), Identity.Hash("/two")] }];
            fake.Roots = [new(Id(8), "/one"), new(Id(8), "/two")];
            fake.Add(801); fake.Items[Id(801)].Path = "/two/old.mkv";
            h.Updated!(h, new() { Item = new CollectionFolder { Id = Guid.ParseExact(Id(8), "N") } });
            await Pump(clock, () => fake.Queries.Count >= 2);
            Assert.Empty(h.Service.CoveredLibraries);
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)) && h.Service.Snapshot.IndexCount == 801);
            await Tick(clock);
            Assert.Empty(SentEvents(h));
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task ImportsBeforeInventoryStaySilent(bool newLibrary)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var first = FixtureLibrary(0) with { Locations = [Identity.Hash("/one")], BaselineComplete = false };
        var fake = new CompatFake { Libraries = [first], Roots = [new(Id(8), "/one")] };
        fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            string folder = newLibrary ? Id(9) : Id(8);
            fake.Libraries = newLibrary ? [first, new(Identity.Hash("new"), folder, [Identity.Hash("/two")], true, false)]
                : [first with { Locations = [Identity.Hash("/one"), Identity.Hash("/two")] }];
            fake.Roots = [new(Id(8), "/one"), new(folder, "/two")];
            if (newLibrary) fake.Membership = id => [Guid.ParseExact(Id(id == Id(8) ? 1 : 2), "N")];
            fake.DescribeFolders = [folder];
            fake.Add(2); fake.Items[Id(2)].Path = "/two/old.mkv"; h.EmitAdd(2);
            await Tick(clock);
            clock.Advance(TimeSpan.FromSeconds(121));
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(folder) && h.Service.Snapshot.IndexCount == 2);
            await Tick(clock);
            Assert.Empty(SentEvents(h));
        }
        finally { await h.Service.StopAsync(default); }
        using var j = new Journal(temp.Path, Path.GetDirectoryName(temp.Path)!, default, TimeSpan.FromSeconds(3), versioned: true);
        Assert.Empty(j.State.RecoveryItems);
    }

    [Fact] public async Task InitialRefreshDoesNotAnnounceCallbacksAfterEarlyEmptyQuery()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0) with { BaselineComplete = false }] };
        bool running = true; Action? complete = null;
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake,
            tasks: RefreshTasks(() => running, callback => complete = callback));
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => fake.Queries.Count == 1);
            await Tick(clock);
            fake.Add(1); h.EmitAdd(1);
            await Tick(clock);
            running = false; complete!();
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)) && h.Service.Snapshot.IndexCount == 1);
            await Tick(clock);
            Assert.Empty(SentEvents(h));
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task PhysicalMappingMustMatchTheResolvedInventory()
    {
        using var temp = new TempDirectory();
        var dir = Directory.CreateDirectory(Path.Combine(temp.Path, "Movies"));
        File.WriteAllText(Path.Combine(dir.FullName, "one.mblink"), "/one");
        File.WriteAllText(Path.Combine(dir.FullName, "two.mblink"), "/two");
        var info = new MediaBrowser.Model.Entities.VirtualFolderInfo { Name = "Movies", ItemId = Id(8), Locations = ["/one", "/two"] };
        var one = new Folder { Id = Guid.NewGuid(), Path = "/one" };
        var two = new Folder { Id = Guid.NewGuid(), Path = "/two" };
        var folder = new CollectionFolder { Id = Guid.ParseExact(Id(8), "N"), PhysicalFolderIds = [one.Id] };
        var manager = Stub.Create<ILibraryManager>((method, args) => method.Name switch
        {
            "GetItemById" => (Guid)args![0]! == folder.Id ? folder : (Guid)args[0]! == one.Id ? one : two,
            "GetVirtualFolders" => new List<MediaBrowser.Model.Entities.VirtualFolderInfo> { info },
            "GetItemIds" => Array.Empty<Guid>(),
            _ => throw new NotSupportedException()
        });
        var compat = new JellyfinCompat(manager, Stub.Create<IUserManager>((_, _) => null),
            Stub.Create<MediaBrowser.Controller.IServerApplicationPaths>((_, _) => temp.Path));
        using var lanes = new LibraryLanes(compat, "fixture", new Clock());
        await Poll(() => lanes.Inventory());
        await Poll(() => Assert.Empty(lanes.Ids(Id(8))));
        folder.PhysicalFolderIds = [one.Id, two.Id];
        await Assert.ThrowsAsync<IOException>(() => Poll(() => lanes.Ids(Id(8))));
        await Poll(() => lanes.Inventory());
        await Poll(() => Assert.Empty(lanes.Ids(Id(8))));
    }

    [Fact] public async Task EvictedPendingAdditionCannotRegainLiveAuthority()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); using var release = new ManualResetEventSlim();
        long now = clock.GetUtcNow().ToUnixTimeSeconds();
        Seed(temp.Path, now);
        // Restore a saturated pending queue while the roster is unavailable.
        // The oldest admission has not reached the index.
        using (var j = new Journal(temp.Path, Path.GetDirectoryName(temp.Path)!, default, TimeSpan.FromSeconds(3), versioned: true))
        {
            for (int i = 1; i <= State.Capacity; i++)
            {
                long at = now - (i == 1 ? 1200 : 600);
                j.State.Apply(new() { Kind = "notice", Notice = Event(i) with
                {
                    Stage = i == 1 ? "pendingAdd" : "pendingRemove", Op = i == 1 ? "add" : "rm",
                    Id = i == 1 ? Id(2) : Id(10000 + i), FirstSeenAt = at, QueuedAt = at, At = at,
                    SetupHash = Identity.Hash("fixture"), Folders = [Id(8)]
                } });
            }
            j.Compact();
        }
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)], Failure = "roster" };
        fake.Add(1); fake.Add(2);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            fake.BlockOp = "ids"; fake.Block = release;
            clock.Advance(TimeSpan.FromMinutes(16));
            await Pump(clock, () => fake.Entered != 0);
            fake.Add(3); h.EmitAdd(3);
            await Pump(clock, () => h.Service.Snapshot.DroppedTotal == 1);
            Assert.Empty(h.Service.CoveredLibraries);
            release.Set();
            await Pump(clock, () => fake.Queries.Count >= 3 && h.Service.Snapshot.DroppedTotal >= 2 && h.Service.CoveredLibraries.Contains(Id(8)));
        }
        finally { release.Set(); await h.Service.StopAsync(default); }
        using var restored = new Journal(temp.Path, Path.GetDirectoryName(temp.Path)!, default, TimeSpan.FromSeconds(3), versioned: true);
        Assert.Equal("recovery", Assert.Single(restored.State.Notices.Values, n => n.Id == Id(2)).Origin);
    }

    [Fact] public async Task StuckDailyAuditCannotWithdrawLiveCoverage()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); using var release = new ManualResetEventSlim();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0) with { BaselineComplete = false }] };
        fake.Add(1); fake.Add(2);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.Snapshot.IndexCount == 2 && h.Service.CoveredLibraries.Contains(Id(8)));
            fake.BlockOp = "get"; fake.BlockedId = Id(2); fake.Block = release;
            clock.Advance(TimeSpan.FromHours(13));
            await Pump(clock, () => fake.Entered != 0);
            clock.Advance(TimeSpan.FromSeconds(20));
            await Tick(clock);
            Assert.Contains(Id(8), h.Service.CoveredLibraries);
            fake.Add(3); h.EmitAdd(3);
            await Pump(clock, () => SentEvents(h).Any(e => e.GetProperty("op").GetString() == "add"));
        }
        finally { release.Set(); await h.Service.StopAsync(default); }
    }

    [Fact] public async Task InventoryAlreadyInFlightCannotClassifyALaterImport()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); using var release = new ManualResetEventSlim();
        var first = FixtureLibrary(0) with { Locations = [Identity.Hash("/one")], BaselineComplete = false };
        var fake = new CompatFake { Libraries = [first], Roots = [new(Id(8), "/one")] };
        fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            fake.BlockOp = "inventory"; fake.Block = release;
            clock.Advance(TimeSpan.FromSeconds(121));
            await Pump(clock, () => fake.Entered != 0);
            fake.Libraries = [first with { Locations = [Identity.Hash("/one"), Identity.Hash("/two")] }];
            fake.Roots = [new(Id(8), "/one"), new(Id(8), "/two")];
            fake.Add(2); fake.Items[Id(2)].Path = "/two/old.mkv"; h.EmitAdd(2);
            release.Set();
            await Pump(clock, () => h.Service.Snapshot.IndexCount == 2);
            await Tick(clock);
        }
        finally { release.Set(); await h.Service.StopAsync(default); }
        using var j = new Journal(temp.Path, Path.GetDirectoryName(temp.Path)!, default, TimeSpan.FromSeconds(3), versioned: true);
        Assert.Empty(j.State.RecoveryItems);
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task DecidedAdditionKeepsLiveCoverage(bool goneAtRetry)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0) with { BaselineComplete = false }], AudienceAllowed = goneAtRetry };
        fake.Add(1);
        bool refuse = goneAtRetry;
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake,
            send: (request, _) => Task.FromResult(refuse && request.RequestUri!.Segments[^1] == "events"
                ? new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)
                : ApprovalResponse(request)));
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            fake.Add(2); h.EmitAdd(2);
            await Pump(clock, () => goneAtRetry ? SentEvents(h).Any() : fake.AudienceCalls > 0);
            await Tick(clock, 3);
            if (goneAtRetry)
            {
                // A stale outbox retry observes the deletion before the next ID comparison.
                fake.CensusIds = fake.Items.Values.Select(i => i.Id).ToArray();
                fake.Items.TryRemove(Id(2), out _);
                refuse = false;
            }
            clock.Advance(TimeSpan.FromSeconds(goneAtRetry ? 1220 : 1810));
            await Pump(clock, () => h.Service.Snapshot.DroppedTotal == 1);
            Assert.Contains(Id(8), h.Service.CoveredLibraries);
            Assert.NotEqual("channelDropped", h.Service.Snapshot.ErrorCode);
            fake.AudienceAllowed = true;
            fake.Add(3); h.EmitAdd(3);
            await Pump(clock, () => SentEvents(h).Any(e => e.GetProperty("id").GetString() == Id(3)));
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task FailedComparisonOnlyRetriesItsLibraryAtInventory(bool cancelled)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        bool broken = true;
        var fake = new CompatFake { Libraries = [FixtureLibrary(0), new(Identity.Hash("other"), Id(9), [], true, true)],
            Membership = id => id == Id(9) && broken
                ? throw (cancelled ? new OperationCanceledException() : new IOException()) : [] };
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.Snapshot.ErrorCode == "reconcileFailed");
            await Tick(clock, 40);
            Assert.Equal(new[] { Id(8), Id(9) }, fake.Queries.ToArray());
            Assert.Contains(Id(8), h.Service.CoveredLibraries);
            fake.Add(1); h.EmitAdd(1);
            await Pump(clock, () => SentEvents(h).Any());
            Assert.Equal("live", Assert.Single(SentEvents(h)).GetProperty("origin").GetString());
            clock.Advance(TimeSpan.FromSeconds(121));
            await Pump(clock, () => fake.Queries.Count >= 3);
            await Tick(clock);
            Assert.Equal(new[] { Id(8), Id(9), Id(9) }, fake.Queries.ToArray());
            broken = false;
            clock.Advance(TimeSpan.FromSeconds(121));
            await Pump(clock, () => h.Service.CoveredLibraries.Count == 2);
            Assert.Equal(new[] { Id(8), Id(9), Id(9), Id(9) }, fake.Queries.ToArray());
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task CancelledRefreshCannotSealANewEmptyLibrary(bool import)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0) with { BaselineComplete = false }] };
        bool running = true; Action? start = null, complete = null;
        var status = TaskCompletionStatus.Cancelled;
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake,
            tasks: RefreshTasks(() => running, callback => complete = callback, callback => start = callback, () => status));
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => fake.Queries.Count == 1);
            await Tick(clock);
            running = false; complete!();
            await Tick(clock);
            Assert.Empty(h.Service.CoveredLibraries);
            Assert.Equal(1, h.Service.Snapshot.BaselineLibrariesRemaining);
            clock.Advance(TimeSpan.FromMinutes(40));
            await Tick(clock);
            Assert.Equal("healthy", h.Service.Health().Health);
            running = true; start!();
            status = TaskCompletionStatus.Cancelled;
            running = false; complete();
            await Tick(clock);
            Assert.Empty(h.Service.CoveredLibraries);
            running = true; start();
            if (import) { fake.Add(1); h.EmitAdd(1); }
            await Tick(clock);
            status = TaskCompletionStatus.Completed;
            running = false; complete();
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            Assert.Equal(import ? 1 : 0, h.Service.Snapshot.IndexCount);
            Assert.Empty(SentEvents(h));
            fake.Add(2); h.EmitAdd(2);
            await Pump(clock, () => SentEvents(h).Any());
            Assert.Equal(Id(2), Assert.Single(SentEvents(h)).GetProperty("id").GetString());
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task LongRefreshParksBaselineAndResumesOnlyNewTitles(bool completionEvent)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0) with { BaselineComplete = false }] };
        for (int i = 1; i <= 200; i++) fake.Add(i);
        bool running = true; Action? complete = null;
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake,
            tasks: RefreshTasks(() => running, callback => complete = callback, last: () => new()
            {
                Status = TaskCompletionStatus.Completed, StartTimeUtc = clock.GetUtcNow().UtcDateTime.AddHours(-1),
                EndTimeUtc = clock.GetUtcNow().UtcDateTime
            }));
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.Snapshot.IndexCount == 200);
            clock.Advance(TimeSpan.FromMinutes(16));
            await Tick(clock);
            Assert.Single(fake.Queries);
            Assert.Equal(200, fake.Reads.Count);
            fake.Add(201); h.EmitAdd(201);
            running = false;
            if (completionEvent) complete!();
            else clock.Advance(TimeSpan.FromSeconds(121));
            await Tick(clock, 25);
            Assert.Contains(Id(8), h.Service.CoveredLibraries);
            Assert.Equal(201, h.Service.Snapshot.IndexCount);
            Assert.Equal(201, fake.Reads.Count);
            Assert.Empty(SentEvents(h));
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task RefreshWaitOnlyStaysHealthyWhileTaskProgressAdvances()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0) with { BaselineComplete = false }] };
        fake.Add(1);
        double progress = 1;
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake,
            tasks: RefreshTasks(() => true, progress: () => progress));
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.Snapshot.IndexCount == 1);
            for (int i = 0; i < 12; i++)
            {
                progress += 4;
                clock.Advance(TimeSpan.FromMinutes(10));
                await Tick(clock, 8);
                Assert.Equal("healthy", h.Service.Health().Health);
                Assert.InRange(Heartbeat.Age(clock, h.Service.Snapshot.UncoveredStamp), 0, 30);
            }
            for (int i = 0; i < 4; i++)
            {
                clock.Advance(TimeSpan.FromMinutes(10));
                await Tick(clock, 8);
            }
            Assert.Equal("not", h.Service.Health().Health);
            Assert.True(Heartbeat.Age(clock, h.Service.Snapshot.UncoveredStamp) > 1800);
            Assert.Single(fake.Queries);
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task MissingSecondRootAllowsLiveAlertsAndLaterImportsSilently()
    {
        using var temp = new TempDirectory(); using var views = new TempDirectory();
        var dir = Directory.CreateDirectory(Path.Combine(views.Path, "Movies"));
        File.WriteAllText(Path.Combine(dir.FullName, "one.mblink"), "/one");
        File.WriteAllText(Path.Combine(dir.FullName, "two.mblink"), "/two");
        foreach (var link in dir.GetFiles("*.mblink")) link.LastWriteTimeUtc = DateTime.UnixEpoch;
        var info = new MediaBrowser.Model.Entities.VirtualFolderInfo { Name = "Movies", ItemId = Id(8), Locations = ["/one", "/two"] };
        var one = new Folder { Id = Guid.NewGuid(), Path = "/one" };
        var two = new Folder { Id = Guid.NewGuid(), Path = "/two" };
        var folder = new CollectionFolder { Id = Guid.ParseExact(Id(8), "N"), PhysicalFolderIds = [one.Id] };
        var clock = new Clock(); var fake = new CompatFake();
        void Add(int id, string root)
        {
            fake.Add(id); fake.Items[Id(id)].Path = root + "/" + id + ".mkv";
        }
        Add(1, "/one");
        var manager = Stub.Create<ILibraryManager>((method, args) => method.Name switch
        {
            "GetItemById" => (Guid)args![0]! == folder.Id ? folder : (Guid)args[0]! == one.Id ? one : two,
            "GetVirtualFolders" => new List<MediaBrowser.Model.Entities.VirtualFolderInfo> { info },
            "GetItemIds" => fake.Items.Values.Where(i => i.Path.StartsWith("/one/", StringComparison.Ordinal) ||
                ((InternalItemsQuery)args![0]!).TopParentIds.Contains(two.Id)).Select(i => i.Id).ToArray(),
            _ => throw new NotSupportedException()
        });
        fake.InventorySource = new JellyfinCompat(manager, Stub.Create<IUserManager>((_, _) => null),
            Stub.Create<MediaBrowser.Controller.IServerApplicationPaths>((_, _) => views.Path));
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => fake.Queries.Count > 0);
            await Tick(clock);
            Assert.Contains(Id(8), h.Service.CoveredLibraries);
            Assert.Equal(1, h.Service.Snapshot.IndexCount);
            Add(2, "/one"); h.EmitAdd(2);
            await Pump(clock, () => SentEvents(h).Any());
            Assert.Equal("live", Assert.Single(SentEvents(h)).GetProperty("origin").GetString());
            Add(3, "/two"); h.EmitAdd(3);
            await Tick(clock);
            Assert.Single(SentEvents(h));
            Assert.Equal(2, h.Service.Snapshot.IndexCount);
            folder.PhysicalFolderIds = [one.Id, two.Id];
            Add(4, "/two"); h.EmitAdd(4);
            clock.Advance(TimeSpan.FromSeconds(121));
            await Pump(clock, () => h.Service.Snapshot.IndexCount == 4 && h.Service.CoveredLibraries.Contains(Id(8)));
            Add(5, "/two"); h.EmitAdd(5);
            await Pump(clock, () => SentEvents(h).Count() >= 2);
            Assert.Equal(new[] { Id(2), Id(5) }, SentEvents(h).Select(e => e.GetProperty("id").GetString()));
        }
        finally { await h.Service.StopAsync(default); }
        using var j = new Journal(temp.Path, Path.GetDirectoryName(temp.Path)!, default, TimeSpan.FromSeconds(3), versioned: true);
        Assert.Empty(j.State.RecoveryItems);
    }
}
