using Jellyfin.Plugin.JellySeeNotifications.Core;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Xunit;
using static Jellyfin.Plugin.JellySeeNotifications.Tests.ProtocolTests;

namespace Jellyfin.Plugin.JellySeeNotifications.Tests;

public sealed partial class ReliabilityTests
{
    [Theory, InlineData(TaskCompletionStatus.Cancelled), InlineData(TaskCompletionStatus.Failed), InlineData(TaskCompletionStatus.Aborted)]
    public async Task PartialImportNeedsCompletedRefreshEvenAfterRestart(TaskCompletionStatus status)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0) with { BaselineComplete = false }] };
        fake.Add(1);
        bool running = true; Action? start = null, finish = null;
        int requested = 0;
        var tasks = RefreshTasks(() => running, f => finish = f, f => start = f, () => status, queue: () => requested++);
        for (int session = 0; session < 2; session++)
        {
            using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake, tasks: tasks);
            await h.Service.StartAsync(default);
            try
            {
                await Pump(clock, () => h.Service.Snapshot.IndexCount == 1 && h.Added != null);
                if (session == 0) { running = false; finish!(); }
                await Tick(clock, 25);
                Assert.Equal(1, h.Service.Snapshot.BaselineLibrariesRemaining);
                clock.Advance(TimeSpan.FromMinutes(45)); await Tick(clock);
                Assert.Equal("healthy", h.Service.Health().Health);
                if (session == 0) { Assert.Equal(0, requested); continue; }
                Assert.Equal(1, requested);
                running = true; start!();
                fake.Add(2); h.EmitAdd(2); await Tick(clock);
                status = TaskCompletionStatus.Completed;
                running = false; finish!();
                await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)) && h.Service.Snapshot.IndexCount == 2);
                await Tick(clock);
                Assert.Empty(SentEvents(h));
                fake.Add(3); h.EmitAdd(3);
                await Pump(clock, () => SentEvents(h).Any());
                Assert.Equal(Id(3), Assert.Single(SentEvents(h)).GetProperty("id").GetString());
            }
            finally { await h.Service.StopAsync(default); }
        }
    }

    [Fact] public void CancellingStillHoldsWork()
    {
        using var lanes = new LibraryLanes(new CompatFake(), "key", new Clock(),
            RefreshTasks(() => false, state: () => TaskState.Cancelling));
        Assert.True(lanes.ScanRunning);
    }

    [Fact] public async Task EmptyLibrarySealsAfterAlreadyRunningRefresh()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0) with { BaselineComplete = false }] };
        bool running = true; Action? finish = null;
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake,
            tasks: RefreshTasks(() => running, f => finish = f));
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => fake.Queries.Count > 0);
            running = false; finish!();
            await Tick(clock, 25);
            Assert.Contains(Id(8), h.Service.CoveredLibraries);
            fake.Add(1); h.EmitAdd(1);
            await Pump(clock, () => SentEvents(h).Any());
            Assert.Equal("live", Assert.Single(SentEvents(h)).GetProperty("origin").GetString());
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task UnmappedSingleRootReopensOldEmptyBaseline()
    {
        using var temp = new TempDirectory(); using var views = new TempDirectory();
        var dir = Directory.CreateDirectory(Path.Combine(views.Path, "Movies"));
        File.WriteAllText(Path.Combine(dir.FullName, "one.mblink"), "/one");
        var info = new MediaBrowser.Model.Entities.VirtualFolderInfo { Name = "Movies", ItemId = Id(8), Locations = ["/one"] };
        var one = new Folder { Id = Guid.NewGuid(), Path = "/one" };
        var folder = new CollectionFolder { Id = Guid.Parse(Id(8)), PhysicalFolderIds = [] };
        var clock = new Clock(); var fake = new CompatFake();
        using (var j = new Journal(temp.Path)) j.Commit(new Change { Kind = "library", Library =
            new(Identity.Hash("Movies"), Id(8), [Identity.Hash("/one")], true, true, 1000) });
        var manager = Stub.Create<ILibraryManager>((method, args) => method.Name switch
        {
            "GetItemById" => (Guid)args![0]! == folder.Id ? folder : one,
            "GetVirtualFolders" => new List<MediaBrowser.Model.Entities.VirtualFolderInfo> { info },
            "GetItemIds" => fake.Items.Values.Select(i => i.Id).ToArray(),
            _ => throw new NotSupportedException()
        });
        fake.InventorySource = new JellyfinCompat(manager, Stub.Create<IUserManager>((_, _) => null),
            Stub.Create<MediaBrowser.Controller.IServerApplicationPaths>((_, _) => views.Path));
        bool running = false; Action? finish = null;
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake,
            tasks: RefreshTasks(() => running, f => finish = f));
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => fake.Queries.Count > 0); await Tick(clock);
            Assert.Equal(1, h.Service.Snapshot.BaselineLibrariesRemaining);
            running = true;
            folder.PhysicalFolderIds = [one.Id];
            fake.Add(1); fake.Items[Id(1)].Path = "/one/old.mkv"; h.EmitAdd(1);
            clock.Advance(TimeSpan.FromSeconds(125)); await Tick(clock);
            running = false; finish!();
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            Assert.Equal(1, h.Service.Snapshot.IndexCount);
            Assert.Empty(SentEvents(h));
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task CompletedFirstAndTransientFailureRetriesBeforeTail(bool completed)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var a = FixtureLibrary(0) with { BaselineComplete = false };
        var b = a with { Id = Id(9), DirectoryKey = Identity.Hash("b"), BaselineComplete = completed };
        if (completed) { using var j = new Journal(temp.Path); j.Commit(new Change { Kind = "library", Library = b }); }
        int attempts = 0;
        var fake = new CompatFake { Libraries = [a, b], Membership = id =>
            id == a.Id && !completed && ++attempts == 1 ? throw new IOException() : [Guid.Parse(Id(1))] };
        fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => fake.Queries.Count >= 2);
            Assert.Equal(completed ? new[] { b.Id, a.Id } : [a.Id, a.Id], fake.Queries.Take(2));
            await Pump(clock, () => h.Service.CoveredLibraries.Count == 2);
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task DisabledTimeDoesNotAgeCoverage()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Added != null);
            await Tick(clock); clock.Advance(TimeSpan.FromHours(2)); await Tick(clock);
            h.Config.Enabled = true;
            await Pump(clock, () => h.Posts.Any(p => p.Route == "heartbeat"));
            using var beat = System.Text.Json.JsonDocument.Parse(h.Posts.First(p => p.Route == "heartbeat").Body);
            Assert.InRange(beat.RootElement.GetProperty("uncoveredAge").GetInt64(), 0, 30);
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task OldRootStillAcceptsAddsAcrossUnfinishedFolderRestart()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var old = FixtureLibrary(clock.GetUtcNow().ToUnixTimeSeconds()) with { Locations = [Identity.Hash("/one")] };
        using (var j = new Journal(temp.Path)) j.Commit(new Change { Kind = "library", Library = old });
        var fake = new CompatFake { Libraries = [old with { Locations = [Identity.Hash("/one"), Identity.Hash("/two")], BaselineComplete = false }],
            Roots = [new(old.Id, "/one"), new(old.Id, "/two")] };
        for (int session = 0; session < 2; session++)
        {
            using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" },
                compat: fake, tasks: RefreshTasks(() => true));
            int queries = fake.Queries.Count;
            await h.Service.StartAsync(default);
            try
            {
                await Pump(clock, () => fake.Queries.Count > queries);
                await Tick(clock);
                if (session == 0) continue;
                fake.Add(1); fake.Items[Id(1)].Path = "/one/new.mkv"; h.EmitAdd(1);
                fake.Add(2); fake.Items[Id(2)].Path = "/two/old.mkv"; h.EmitAdd(2);
                await Tick(clock, 30);
                Assert.Equal(1, h.Service.Snapshot.IndexCount);
                Assert.Equal(Id(1), Assert.Single(SentEvents(h)).GetProperty("id").GetString());
            }
            finally { await h.Service.StopAsync(default); }
        }
    }
}
