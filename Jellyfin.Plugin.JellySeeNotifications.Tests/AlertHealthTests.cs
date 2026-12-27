using System.Net;
using Jellyfin.Plugin.JellySeeNotifications.Core;
using Xunit;
using static Jellyfin.Plugin.JellySeeNotifications.Tests.ProtocolTests;

namespace Jellyfin.Plugin.JellySeeNotifications.Tests;

public sealed partial class ReliabilityTests
{
    [Theory] [InlineData(0)] [InlineData(420)]
    public async Task MissedHeartbeatRetriesAfterFiveMinutesOrLongerHint(int hint)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        int attempts = 0;
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" },
            send: (request, _) =>
            {
                if (++attempts != 2) return Task.FromResult(ApprovalResponse(request));
                var failure = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                if (hint != 0) failure.Headers.RetryAfter = new(TimeSpan.FromSeconds(hint));
                return Task.FromResult(failure);
            });
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => attempts == 1 && h.Service.Health().Health == "healthy");
            clock.Advance(TimeSpan.FromMinutes(10));
            await Pump(clock, () => h.Service.Snapshot.ErrorCode == "relayUnreachable");
            await Tick(clock, 3);
            clock.Advance(TimeSpan.FromSeconds(Math.Max(hint, 300) - 20));
            await Tick(clock, 5);
            Assert.Equal(2, attempts);
            await Tick(clock, 20);
            Assert.Equal(3, attempts);
            Assert.Equal("healthy", h.Service.Health().Health);
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task RetiredBacklogCannotDegradeReplacement()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        long now = clock.GetUtcNow().ToUnixTimeSeconds();
        Seed(temp.Path, now, outbox: true);
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "new",
            RetiredSecrets = [new() { Secret = "fixture", RetiredAt = now }] }, compat: fake,
            send: (r, _) => Task.FromResult(r.RequestUri!.Segments[^1] == "events" ?
                new HttpResponseMessage(HttpStatusCode.Unauthorized) : ApprovalResponse(r)));
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => SentEvents(h).Any());
            await AdvanceTo(clock, h, clock.GetTimestamp(), 660);
            Assert.Equal(1, h.Service.Snapshot.OutboxDepth);
            Assert.Null(h.Service.Snapshot.OldestReadyStamp);
            Assert.Equal("healthy", h.Service.Health().Health);
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task EmptyServerClearsResolvedLibraryTimeout()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Failure = "timeout" };
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.Snapshot.ErrorCode == "requiredCallTimeout");
            await Tick(clock, 20);
            Assert.Equal("not", h.Service.Health().Health);
            fake.Failure = null;
            await AdvanceTo(clock, h, clock.GetTimestamp(), 150);
            Assert.True(fake.Polls >= 2);
            Assert.Equal("healthy", h.Service.Health().Health);
        }
        finally { fake.Failure = null; await h.Service.StopAsync(default); }
    }
}
