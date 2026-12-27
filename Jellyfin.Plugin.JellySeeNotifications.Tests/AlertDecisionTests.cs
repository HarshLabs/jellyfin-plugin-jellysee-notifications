using Jellyfin.Plugin.JellySeeNotifications.Core;
using Xunit;
using static Jellyfin.Plugin.JellySeeNotifications.Tests.ProtocolTests;

namespace Jellyfin.Plugin.JellySeeNotifications.Tests;

public sealed partial class ReliabilityTests
{
    [Fact] public async Task UniqueRenameDuringRemovalHoldUsesNewRoute()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var original = FixtureLibrary(0) with { Locations = [Identity.Hash("movies")], BaselineComplete = false };
        var fake = new CompatFake { Libraries = [original] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            Assert.True(fake.Items.TryRemove(Id(1), out var movie)); h.EmitRemove(movie);
            await Pump(clock, () => h.Service.Snapshot.IndexCount == 0);
            fake.Libraries = [original with { DirectoryKey = Identity.Hash("rename"), Id = Id(9) }];
            await AdvanceTo(clock, h, clock.GetTimestamp(), 660);
            var sent = Assert.Single(SentEvents(h), x => x.GetProperty("op").GetString() == "rm");
            Assert.Equal(Id(9), sent.GetProperty("f")[0].GetString());
        }
        finally { await h.Service.StopAsync(default); }
    }
}
