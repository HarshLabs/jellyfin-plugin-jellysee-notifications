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
}
