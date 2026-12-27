using System.Net;
using Jellyfin.Plugin.JellySeeNotifications.Core;
using Xunit;
using static Jellyfin.Plugin.JellySeeNotifications.Tests.ProtocolTests;

namespace Jellyfin.Plugin.JellySeeNotifications.Tests;

public sealed partial class ReliabilityTests
{
    [Theory] [InlineData(25)] [InlineData(-25)]
    public async Task DayScaleClockStepPreservesQueueAndRemovalAges(int hours)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        long now = clock.GetUtcNow().ToUnixTimeSeconds();
        Seed(temp.Path, now, binding: true, outbox: true);
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1); fake.Add(2);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake,
            send: (r, _) => Task.FromResult(r.RequestUri!.Segments[^1] == "events" ?
                new HttpResponseMessage(HttpStatusCode.Unauthorized) : ApprovalResponse(r)));
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)) && SentEvents(h).Any() && h.Service.Snapshot.IndexCount == 2);
            Assert.True(fake.Items.TryRemove(Id(2), out var removed)); h.EmitRemove(removed);
            await Pump(clock, () => h.Service.Snapshot.IndexCount == 1);
            clock.Jump(TimeSpan.FromHours(hours));
            await AdvanceTo(clock, h, clock.GetTimestamp(), 670);
        }
        finally { await h.Service.StopAsync(default); }
        using var j = new Journal(temp.Path, Path.GetDirectoryName(temp.Path)!, default, TimeSpan.FromSeconds(3), versioned: true);
        Assert.True(j.State.Tombstones.ContainsKey(Id(2)));
        Assert.Equal("outbox", Assert.Single(j.State.Notices.Values, n => n.Op == "rm").Stage);
        var add = j.State.Notices[Id(100)];
        Assert.Equal(now, add.FirstSeenAt);
        Assert.InRange(clock.GetUtcNow().ToUnixTimeSeconds() - add.QueuedAt, 670, 850);
    }
}
