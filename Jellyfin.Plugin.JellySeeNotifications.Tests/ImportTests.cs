using Jellyfin.Plugin.JellySeeNotifications.Core;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Xunit;
using static Jellyfin.Plugin.JellySeeNotifications.Tests.ProtocolTests;

namespace Jellyfin.Plugin.JellySeeNotifications.Tests;

public sealed partial class ReliabilityTests
{
    private sealed class ImportLibrary : IDisposable
    {
        private readonly TempDirectory views = new();
        private readonly MediaBrowser.Model.Entities.VirtualFolderInfo info = new() { Name = "Movies", ItemId = Id(8), Locations = [] };
        private readonly CollectionFolder folder = new() { Id = Guid.Parse(Id(8)), PhysicalFolderIds = [] };
        private readonly Dictionary<Guid, Folder> physical = [];
        internal readonly CompatFake Fake = new();
        internal readonly Clock Clock = new();

        internal ImportLibrary()
        {
            var manager = Stub.Create<ILibraryManager>((method, args) => method.Name switch
            {
                "GetItemById" => (Guid)args![0]! == folder.Id ? folder : physical[(Guid)args[0]!],
                "GetVirtualFolders" => new List<MediaBrowser.Model.Entities.VirtualFolderInfo> { info },
                "GetItemIds" => Fake.Items.Values.Select(i => i.Id).ToArray(),
                _ => throw new NotSupportedException()
            });
            Fake.InventorySource = new JellyfinCompat(manager, Stub.Create<IUserManager>((_, _) => null),
                Stub.Create<MediaBrowser.Controller.IServerApplicationPaths>((_, _) => views.Path));
            Location("one", Clock.GetUtcNow().UtcDateTime.AddDays(-1));
            Film(1);
        }

        internal void Location(string name, DateTime added)
        {
            var root = new Folder { Id = Guid.NewGuid(), Path = "/" + name };
            physical.Add(root.Id, root);
            info.Locations = [.. info.Locations, root.Path];
            folder.PhysicalFolderIds = [.. folder.PhysicalFolderIds, root.Id];
            var dir = Directory.CreateDirectory(Path.Combine(views.Path, info.Name!));
            var link = Path.Combine(dir.FullName, name + ".mblink");
            File.WriteAllText(link, root.Path);
            File.SetLastWriteTimeUtc(link, added);
        }

        internal void Film(int id, string location = "one")
        {
            Fake.Add(id);
            Fake.Items[Id(id)].Path = $"/{location}/{id}.mkv";
        }

        public void Dispose() => views.Dispose();
    }

    [Theory, InlineData(true, false), InlineData(false, false), InlineData(false, true)]
    public async Task RefreshOvertakesCompletedHistoryBeforeSealing(bool duringHistoryRead, bool completesDuringComparison)
    {
        using var temp = new TempDirectory(); using var lib = new ImportLibrary();
        using var release = new ManualResetEventSlim();
        var clock = lib.Clock;
        var last = FinishedScan(clock);
        bool running = false; Action? start = null, finish = null;
        var status = TaskCompletionStatus.Cancelled;
        TaskResult ReadHistory()
        {
            var sampled = last;
            if (duringHistoryRead && last.Status == TaskCompletionStatus.Completed)
            {
                running = true; start!();
                last = new() { Status = status };
                running = false; finish!();
            }
            return sampled;
        }
        if (!duringHistoryRead) { lib.Fake.BlockOp = "ids"; lib.Fake.Block = release; }
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: lib.Fake,
            tasks: RefreshTasks(() => running, f => finish = f, f => start = f, () => status, last: ReadHistory));
        await h.Service.StartAsync(default);
        try
        {
            if (!duringHistoryRead)
            {
                await Pump(clock, () => lib.Fake.Entered > 0);
                running = true; start!();
                if (completesDuringComparison)
                {
                    status = TaskCompletionStatus.Completed;
                    running = false; finish!();
                    release.Set();
                    await h.StepUntil(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
                    Assert.Equal(2, lib.Fake.Queries.Count);
                    Assert.Empty(SentEvents(h));
                    return;
                }
                release.Set();
                await h.StepUntil(clock, () => h.Service.Snapshot.IndexCount == 1);
                Assert.Empty(h.Service.CoveredLibraries);
                running = false; finish!();
            }
            await h.StepUntil(clock, () => h.Service.Snapshot.IndexCount == 1 && h.Service.Snapshot.UncoveredStamp == null);
            Assert.Empty(h.Service.CoveredLibraries);
            running = true; start!();
            lib.Film(2); h.EmitAdd(2);
            status = TaskCompletionStatus.Completed;
            running = false; finish!();
            await h.StepUntil(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            Assert.Equal(2, h.Service.Snapshot.IndexCount);
            Assert.Empty(SentEvents(h));
        }
        finally { release.Set(); await h.Service.StopAsync(default); }
    }

    [Fact] public async Task CompletedHistorySealsFirstComparisonAndNextFilmIsAudible()
    {
        using var temp = new TempDirectory(); using var lib = new ImportLibrary();
        var clock = lib.Clock;
        var last = FinishedScan(clock);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: lib.Fake,
            tasks: RefreshTasks(() => false, last: () => last));
        await h.Service.StartAsync(default);
        try
        {
            await h.StepUntil(clock, () => h.Service.Snapshot.IndexCount == 1);
            Assert.Single(lib.Fake.Queries);
            Assert.Contains(Id(8), h.Service.CoveredLibraries);
            lib.Film(2); h.EmitAdd(2);
            await h.StepUntil(clock, () => SentEvents(h).Any());
            var film = Assert.Single(SentEvents(h));
            Assert.Equal(Id(2), film.GetProperty("id").GetString());
            Assert.Equal("live", film.GetProperty("origin").GetString());
            Assert.False(film.TryGetProperty("quiet", out _));
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Theory, InlineData("Cancelled"), InlineData("Failed"), InlineData("Aborted"), InlineData("missing"),
        InlineData("older"), InlineData("equal"), InlineData("unreadable")]
    public async Task UnprovenHistoryWaitsSilentlyForCompletedScan(string reason)
    {
        using var temp = new TempDirectory(); using var lib = new ImportLibrary();
        var clock = lib.Clock;
        var last = FinishedScan(clock);
        lib.Location("two", last.StartTimeUtc.AddMinutes(reason == "older" ? 1 : reason == "equal" ? 0 : -1));
        if (Enum.TryParse<TaskCompletionStatus>(reason, out var status)) last.Status = status;
        int historyReads = 0;
        TaskResult? ReadHistory()
        {
            Interlocked.Increment(ref historyReads);
            return reason switch { "missing" => null, "unreadable" => throw new IOException(), _ => last };
        }
        bool running = false; Action? start = null, finish = null;
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: lib.Fake,
            tasks: RefreshTasks(() => running, f => finish = f, f => start = f, last: ReadHistory));
        await h.Service.StartAsync(default);
        try
        {
            await h.StepUntil(clock, () => h.Service.Snapshot.IndexCount == 1);
            for (int i = 0; i < 5; i++)
            {
                await h.Step(clock, TimeSpan.FromMinutes(10));
                await h.Step(clock, TimeSpan.FromSeconds(1));
            }
            Assert.Single(lib.Fake.Queries);
            Assert.Equal(1, historyReads);
            Assert.Equal(1, h.Service.Snapshot.BaselineLibrariesRemaining);
            Assert.Empty(h.Service.CoveredLibraries);
            Assert.Equal("healthy", h.Service.Health().Health);
            using var beat = System.Text.Json.JsonDocument.Parse(h.Posts.Last(p => p.Route == "heartbeat").Body);
            Assert.Equal(0, beat.RootElement.GetProperty("uncoveredAge").GetInt64());
            Assert.False(beat.RootElement.GetProperty("requiredCallStuck").GetBoolean());
            running = true; start!();
            lib.Film(2, "two"); h.EmitAdd(2);
            await h.Step(clock, TimeSpan.FromSeconds(10));
            running = false; finish!();
            await h.StepUntil(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            Assert.Equal(2, h.Service.Snapshot.IndexCount);
            Assert.Empty(SentEvents(h));
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task NewFolderNeedsHistoryAfterItsOwnShortcut(bool newer)
    {
        using var temp = new TempDirectory(); using var lib = new ImportLibrary();
        var clock = lib.Clock;
        var last = FinishedScan(clock);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: lib.Fake,
            tasks: RefreshTasks(() => false, last: () => last));
        await h.Service.StartAsync(default);
        try
        {
            await h.StepUntil(clock, () => h.Service.Snapshot.IndexCount == 1);
            Assert.Contains(Id(8), h.Service.CoveredLibraries);
            lib.Location("two", clock.GetUtcNow().UtcDateTime);
            lib.Film(2, "two");
            // A scan can finish before the plugin first learns about the new folder.
            if (newer) { last.StartTimeUtc = clock.GetUtcNow().UtcDateTime.AddSeconds(1); last.EndTimeUtc = last.StartTimeUtc.AddMinutes(1); }
            await h.Step(clock, TimeSpan.FromSeconds(125));
            await h.StepUntil(clock, () => h.Service.Snapshot.IndexCount == 2);
            Assert.Equal(newer, h.Service.CoveredLibraries.Contains(Id(8)));
            Assert.Empty(SentEvents(h));
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task RestartDuringFirstScanNeedsFreshCompletion(bool shutdown)
    {
        using var temp = new TempDirectory(); using var lib = new ImportLibrary();
        var clock = lib.Clock;
        using (var first = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" },
            compat: lib.Fake, tasks: RefreshTasks(() => true)))
        {
            await first.Service.StartAsync(default);
            try { await first.StepUntil(clock, () => first.Service.Snapshot.IndexCount == 1); }
            finally { await first.Service.StopAsync(default); }
        }
        var last = FinishedScan(clock);
        if (shutdown) last.Status = TaskCompletionStatus.Aborted;
        else { last.StartTimeUtc = last.StartTimeUtc.AddDays(-2); last.EndTimeUtc = last.EndTimeUtc.AddDays(-2); }
        bool running = false; Action? start = null, finish = null;
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: lib.Fake,
            tasks: RefreshTasks(() => running, f => finish = f, f => start = f, last: () => last));
        await h.Service.StartAsync(default);
        try
        {
            await h.StepUntil(clock, () => lib.Fake.Queries.Count >= 2 && h.Service.Snapshot.UncoveredStamp == null);
            Assert.Empty(h.Service.CoveredLibraries);
            running = true; start!();
            lib.Film(2); h.EmitAdd(2);
            running = false; finish!();
            await h.StepUntil(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            Assert.Equal(2, h.Service.Snapshot.IndexCount);
            Assert.Empty(SentEvents(h));
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Theory, InlineData(TaskCompletionStatus.Cancelled), InlineData(TaskCompletionStatus.Failed), InlineData(TaskCompletionStatus.Aborted)]
    public async Task PartialImportNeedsCompletedRefreshEvenAfterRestart(TaskCompletionStatus status)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0) with { BaselineComplete = false }] };
        fake.Add(1);
        bool running = true; Action? start = null, finish = null;
        var tasks = RefreshTasks(() => running, f => finish = f, f => start = f, () => status);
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
                if (session == 0) continue;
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

    // Jellyfin 12.1 and later drop the scan of a library that is added while
    // another scan runs. That scan completes without ever reaching the library.
    [Theory, InlineData("seen"), InlineData("missed"), InlineData("unreadable"), InlineData("path")]
    public async Task LibraryAddedDuringOlderScanWaitsForTheNextOne(string variant)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var library = FixtureLibrary(0) with { BaselineComplete = false };
        var began = clock.GetUtcNow().UtcDateTime;
        var fake = new CompatFake { Libraries = [library], Shortcut = variant == "unreadable" ? null : began.AddSeconds(variant == "path" ? -10 : 10) };
        bool running = variant != "path"; Action? start = null, finish = null; TaskResult? done = null;
        TaskResult Finished() => done = new() { Status = TaskCompletionStatus.Completed, StartTimeUtc = began, EndTimeUtc = clock.GetUtcNow().UtcDateTime };
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake,
            tasks: RefreshTasks(() => running, f => finish = f, f => start = f, last: () => done, run: () => done));
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => fake.Queries.Count > 0, 0.1);
            if (variant == "path")
            {
                began = clock.GetUtcNow().UtcDateTime; running = true; start!();
                await Tick(clock, 5);
                // The scan was seen from its start, but the folder came later.
                fake.Shortcut = clock.GetUtcNow().UtcDateTime;
                fake.Libraries = [library with { Locations = [.. library.Locations, Identity.Hash("/added")] }];
                await Tick(clock, 130);
            }
            Finished(); running = false;
            if (variant != "missed") finish!();
            await Tick(clock, 400);
            Assert.DoesNotContain(Id(8), h.Service.CoveredLibraries);

            began = clock.GetUtcNow().UtcDateTime; running = true; start!();
            for (int i = 1; i <= 3; i++) { fake.Add(i); h.EmitAdd(i); }
            await Tick(clock, 5);
            Finished(); running = false; finish!();
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            await Tick(clock, 60);
            Assert.Empty(SentEvents(h));
            fake.Add(9); h.EmitAdd(9);
            await Pump(clock, () => SentEvents(h).Any());
            var film = Assert.Single(SentEvents(h));
            Assert.Equal(Id(9), film.GetProperty("id").GetString());
            Assert.Equal("live", film.GetProperty("origin").GetString());
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task UnmappedSingleRootReopensOldEmptyBaseline()
    {
        using var temp = new TempDirectory(); using var views = new TempDirectory();
        var dir = Directory.CreateDirectory(Path.Combine(views.Path, "Movies"));
        File.WriteAllText(Path.Combine(dir.FullName, "one.mblink"), "/one");
        File.SetLastWriteTimeUtc(Path.Combine(dir.FullName, "one.mblink"), DateTime.UnixEpoch);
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
