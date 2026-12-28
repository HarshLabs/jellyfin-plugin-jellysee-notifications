using Jellyfin.Plugin.JellySeeNotifications.Core;
using Xunit;
using static Jellyfin.Plugin.JellySeeNotifications.Tests.ProtocolTests;

namespace Jellyfin.Plugin.JellySeeNotifications.Tests;

public sealed partial class ReliabilityTests
{
    private static void FillRecovery(Journal journal, int count)
    {
        journal.Commit(new Change { Kind = "recovery", Recovery = new(Id(999999), Setup, 1000, true) });
        for (int i = 1; i <= count; i++)
        {
            var item = new RecoveryItem(Id(i), Id(999999), Setup, Id(i + 200000));
            journal.State.RecoveryItems.Add(item.Key, item);
            journal.State.Index.Add(item.Id, new(item.Id, "Movie", [Id(8)], null, 1, 0));
        }
    }

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "io")]
    private static extern ref StateIoWorker Worker(Journal journal);
    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "extraTicks")]
    private static extern ref long ExtraTicks(StateIoWorker worker);

    // The grant and its effect are checked apart, so neither depends on how
    // fast the machine replays a large file.
    [Fact] public void LargeReplayAndCompactionExtendTheBaseDeadline()
    {
        using var temp = new TempDirectory();
        using (var journal = new Journal(temp.Path, Path.GetDirectoryName(temp.Path), default, TimeSpan.FromSeconds(300)))
        {
            FillRecovery(journal, 50000);
            journal.Compact();
        }
        using var reopened = new Journal(temp.Path, Path.GetDirectoryName(temp.Path), default, TimeSpan.FromSeconds(300));
        Assert.True(ExtraTicks(Worker(reopened)) > TimeSpan.TicksPerSecond);
        Assert.Equal(50000, reopened.State.Index.Count);
        _ = reopened.DiskBytes; Assert.Equal(0, ExtraTicks(Worker(reopened)));
        reopened.Compact();
        Assert.True(ExtraTicks(Worker(reopened)) > TimeSpan.TicksPerSecond);
    }

    [Theory, InlineData(true), InlineData(false)]
    public void OnlyGrantedTransferTimeExtendsTheDeadline(bool granted)
    {
        using var release = new ManualResetEventSlim();
        using var worker = new StateIoWorker(default, TimeSpan.FromMilliseconds(200), () => { });
        try
        {
            void Work() { if (granted) worker.AllowTransfer(2 * Journal.MaxFile); release.Wait(TimeSpan.FromMilliseconds(1000)); }
            if (granted) worker.Invoke(Work);
            else Assert.Throws<StatePersistenceException>(() => worker.Invoke(Work));
        }
        finally { release.Set(); }
    }

    [Theory, InlineData(true), InlineData(false)]
    public void InterruptedCompactionReclaimsRepeatedSuffix(bool snapshotPublished)
    {
        using var temp = new TempDirectory();
        var row = new Change { Kind = "recoveryItem", RecoveryItem = new(Id(1), Id(2), Setup, Id(3)) };
        string log = Path.Combine(temp.Path, "journal.ndjson");
        using (var journal = new Journal(temp.Path))
        {
            if (!snapshotPublished) journal.Commit(row);
            journal.Commit(new Change { Kind = "health", Health = new(99) });
        }
        byte[] prefix = File.ReadAllBytes(log);
        if (snapshotPublished)
        {
            using var journal = new Journal(temp.Path);
            journal.Compact();
        }
        using (var journal = new Journal(temp.Path)) journal.Commit(row);
        if (snapshotPublished) File.WriteAllBytes(log, [..prefix, ..File.ReadAllBytes(log)]);
        using var reopened = new Journal(temp.Path);
        Assert.Single(reopened.State.RecoveryItems);
        Assert.Equal(99, reopened.State.Health.Dropped);
        // Windows refuses a reader that does not allow the journal's open writer.
        using var reader = new StreamReader(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        Assert.Equal(snapshotPublished ? 1 : 2, reader.ReadToEnd().Count(c => c == '\n'));
    }

    [Fact] public async Task InventoryCannotConsumeTheJournalDrainReserve()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var roots = Enumerable.Range(1, 1024).Select(i => Identity.Hash(Id(i))).ToArray();
        var fake = new CompatFake
        {
            Libraries = Enumerable.Range(1, 2000).Select(i => new Library(Identity.Hash(Id(i)), Id(i), roots, true, false)).ToArray()
        };
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => fake.Polls != 0);
            await Pump(clock, () => h.Service.Snapshot.ErrorCode == "inventoryIncomplete" ||
                new FileInfo(Path.Combine(temp.Path, "v6", "journal.ndjson")).Length > 1000000);
            Assert.Equal("inventoryIncomplete", h.Service.Snapshot.ErrorCode);
            Assert.Empty(h.Service.CoveredLibraries);
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public void CombinedRecoveryAndOriginalObligationsRemainReplayable()
    {
        using var temp = new TempDirectory();
        using (var journal = new Journal(temp.Path, Path.GetDirectoryName(temp.Path), default, TimeSpan.FromSeconds(300)))
        {
            FillRecovery(journal, State.IndexCapacity);
            for (int i = 1; i <= State.IndexCapacity; i++)
            {
                string id = Id(i + 500000);
                journal.State.Lifecycles.Add(id, 1);
                journal.State.Tombstones.Add(id, new(id, 1, 1001, 1, new(Id(i), 1000, Setup)));
            }
            journal.Compact();
            Assert.InRange(new FileInfo(Path.Combine(temp.Path, "journal.ndjson")).Length, 1L, Journal.MaxFile / 2);
            journal.Commit(new Change { Kind = "notice", Notice = Event(1) });
            journal.Compact();
            journal.Commit(new Change { Kind = "retire", Key = Id(1) });
        }
        using var resumed = new Journal(temp.Path);
        Assert.False(resumed.RecoveredCorruption);
        Assert.Equal(State.IndexCapacity, resumed.State.Tombstones.Count);
        Assert.Equal(State.IndexCapacity, resumed.State.RecoveryItems.Count);
        Assert.Equal(State.IndexCapacity, resumed.State.Index.Count);
        Assert.Empty(resumed.State.Notices);
    }

    [Fact] public void FullOutboxAndLargeRecoveryCompactAndDrain()
    {
        using var temp = new TempDirectory();
        string[] audience = Enumerable.Range(1, Wire.MaxUsers).Select(i => i.ToString("x16")).ToArray();
        using (var journal = new Journal(temp.Path, Path.GetDirectoryName(temp.Path), default, TimeSpan.FromSeconds(300)))
        {
            FillRecovery(journal, 150000);
            for (int i = 1; i <= State.Capacity; i++)
                journal.State.Notices.Add(Id(i), Event(i) with { SetupHash = Setup, Audience = audience });
            journal.Compact();
            Assert.True(journal.DiskBytes <= Journal.MaxFile);
        }
        using var reopened = new Journal(temp.Path);
        Assert.False(reopened.RecoveredCorruption);
        Assert.Equal(150000, reopened.State.Index.Count);
        Assert.Equal(150000, reopened.State.RecoveryItems.Count);
        Assert.Equal(State.Capacity, reopened.State.Notices.Count);
        using var lanes = new LibraryLanes(new CompatFake(), "fixture", TimeProvider.System);
        var engine = new Engine(reopened, lanes, "fixture");
        engine.Acknowledge(reopened.State.Notices.Keys.Take(50).ToHashSet(), 200);
        Assert.Equal(State.Capacity - 50, reopened.State.Notices.Count);
    }
}
