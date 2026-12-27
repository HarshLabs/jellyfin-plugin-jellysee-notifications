using Jellyfin.Plugin.JellySeeNotifications.Core;
using Xunit;
using static Jellyfin.Plugin.JellySeeNotifications.Tests.ProtocolTests;

namespace Jellyfin.Plugin.JellySeeNotifications.Tests;

public sealed partial class ReliabilityTests
{
    [Fact] public async Task SlowInitialIdsRecoverAtNextInventory()
    {
        using var temp = new TempDirectory();
        var clock = new Clock();
        Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        using var release = new ManualResetEventSlim();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)], Block = release, BlockOp = "ids" };
        fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => fake.Entered != 0);
            clock.Advance(TimeSpan.FromSeconds(121));
            await Pump(clock, () => h.Service.Snapshot.ErrorCode == "libraryStalled");
            Assert.Empty(h.Service.CoveredLibraries);
            release.Set();
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            Assert.True(fake.Queries.Count >= 2);
            Assert.Equal("healthy", h.Service.Health().Health);
        }
        finally { release.Set(); await h.Service.StopAsync(default); }
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task QueuedTimeDoesNotSpendCallBudget(bool inventory)
    {
        var clock = new Clock();
        using var release = new ManualResetEventSlim();
        var fake = new CompatFake { Block = release, BlockOp = inventory ? "ids" : "get", BlockedId = Id(1) };
        fake.Add(1); fake.Add(101); fake.Add(102);
        using var lanes = new LibraryLanes(fake, "key", clock);
        try
        {
            if (inventory) Assert.Throws<LibraryPendingException>(() => lanes.Ids(Id(8)));
            else Assert.Throws<LibraryPendingException>(() => lanes.Read(Id(1), 1000, 1000));
            await Until(() => fake.Entered > 0);
            LibraryLanes.Submission? result = null;
            void Check()
            {
                if (inventory) lanes.Inventory();
                else result = lanes.Handoff(Setup, [Event(1), Event(2)], [], 1000);
            }
            Assert.Throws<LibraryPendingException>(Check);
            clock.Advance(TimeSpan.FromSeconds(inventory ? 20 : 2));
            Assert.Throws<LibraryPendingException>(Check);
            release.Set();
            await Poll(Check);
            if (!inventory) Assert.Equal(2, result!.Decisions.Length);
        }
        finally { release.Set(); }
    }

    [Fact] public async Task OneFailedAuditItemKeepsItsSuccessfulNeighbours()
    {
        var fake = new CompatFake { Failure = "metadata" };
        fake.Add(1); fake.Add(2); fake.Add(3);
        using var lanes = new LibraryLanes(fake, "key", new Clock());
        ItemRead[] reads = [];
        await Poll(() => reads = lanes.ReadBatch("audit", [Id(1), Id(2), Id(3)], 0, 3, 1000, audit: true));
        Assert.Equal(new[] { Id(1), Id(3) }, reads.Where(r => r.Item != null).Select(r => r.Item!.Title.Id));
        Assert.Equal(1, fake.LookupFailures);
    }
}
