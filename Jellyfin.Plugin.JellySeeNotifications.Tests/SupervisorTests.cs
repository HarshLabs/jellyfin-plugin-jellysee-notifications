using System.Net;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Data.Events;
using Jellyfin.Database.Implementations.Enums;
using User = Jellyfin.Database.Implementations.Entities.User;
using Jellyfin.Plugin.JellySeeNotifications.Core;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Xunit;
using static Jellyfin.Plugin.JellySeeNotifications.Tests.ProtocolTests;

namespace Jellyfin.Plugin.JellySeeNotifications.Tests;

public sealed partial class ReliabilityTests
{
    private static HttpResponseMessage Unavailable(int seconds) => new(HttpStatusCode.ServiceUnavailable)
    { Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds)) } };

    [Fact] public async Task BindingRetryAfterOutlivesJournal()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds(), binding: true);
        string log = Path.Combine(temp.Path, "v6", "journal.ndjson");
        int opens = 0, calls = 0;
        long sent = 0;
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" },
            factory: (path, root, ct, owner) => {
                if (++opens == 2) { Directory.Delete(log); File.Move(log + ".saved", log); }
                return new Journal(path, root, ct, TimeSpan.FromSeconds(3), owner, versioned: true);
            }, retry: (_, _) => Task.CompletedTask,
            send: (request, _) => {
                if (request.RequestUri!.Segments[^1] == "bindings" && ++calls == 1)
                {
                    sent = clock.GetTimestamp();
                    File.Move(log, log + ".saved"); Directory.CreateDirectory(log);
                    return Task.FromResult(Unavailable(60));
                }
                return Task.FromResult(ApprovalResponse(request));
            });
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => opens == 2 && !h.Service.Snapshot.StorageUnavailable);
            await Pump(clock, () => calls > 1 || clock.GetElapsedTime(sent).TotalSeconds > 40);
            Assert.Equal(1, calls);
            await Pump(clock, () => calls > 1);
            Assert.True(clock.GetElapsedTime(sent).TotalSeconds >= 60);
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public void RetryBackoffVariesWithinEachWindow()
    {
        var failure = new SendResult(false, [], "relayUnreachable");
        var ratios = Enumerable.Range(1, 8).Select(i => NotificationService.ProbeDelay(failure, i).TotalSeconds / Math.Pow(2, i)).ToArray();
        Assert.All(ratios, ratio => Assert.InRange(ratio, 0.5, 1.5));
        Assert.True(ratios.Distinct().Count() > 1);
    }

    [Fact] public async Task ApprovedBindingResetsNextRetry()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        int calls = 0;
        long since = 0;
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" },
            send: (req, _) => {
                if (req.RequestUri!.Segments[^1] == "bindings" && ++calls % 2 == 1)
                {
                    since = clock.GetTimestamp();
                    return Task.FromResult(Unavailable(0));
                }
                return Task.FromResult(ApprovalResponse(req));
            });
        await h.Service.StartAsync(default);
        try
        {
            for (int i = 0; i < 4; i++)
            {
                var bind = h.Service.Bind(Id(999), "profile", UserHash, default);
                await Pump(clock, () => bind.IsCompleted);
                Assert.False(await bind);
                var retry = h.Service.Bind(Id(999), "profile", UserHash, default);
                await Pump(clock, () => retry.IsCompleted);
                Assert.True(await retry);
                Assert.InRange(clock.GetElapsedTime(since).TotalSeconds, 1, 7);
            }
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task OnlySuccessfulOpenRecordsRecovery()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        int opens = 0;
        using var h = new ServiceHarness(temp.Path, clock, new(),
            factory: (path, root, ct, owner) => ++opens <= 3 ? throw new IOException() :
                new Journal(path, root, ct, TimeSpan.FromSeconds(3), owner),
            retry: (_, _) => Task.CompletedTask);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => !h.Service.Snapshot.StorageUnavailable);
            Assert.Single(JsonSerializer.SerializeToElement(h.Service.Diagnostics()).GetProperty("causes")
                .EnumerateArray(), e => e.GetProperty("Cause").GetString() == "stateRecovered");
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task EveryPublishedDiagnosticsFileIsComplete()
    {
        using var temp = new TempDirectory();
        string path = Path.Combine(temp.Path, "diagnostics", "diagnostics.ndjson");
        using var ring = new DiagnosticsRing(() => (temp.Path, Path.GetDirectoryName(temp.Path)!), TimeProvider.System);
        for (int i = 0; i < 1024; i++) ring.Record("stateUnavailable");
        await Until(() => File.Exists(path) && File.ReadAllLines(path).Length == 1024);
        for (int i = 0; i < 200; i++)
        {
            ring.Record("stateRecovered");
            await Task.Delay(1);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            Assert.Equal(1024, reader.ReadToEnd().Count(c => c == '\n'));
        }
    }

    [Fact] public async Task DiagnosticsKeepGoodLinesAcrossDamage()
    {
        using var temp = new TempDirectory();
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "diagnostics"));
        string path = Path.Combine(folder.FullName,"diagnostics.ndjson");
        string line = JsonSerializer.Serialize(new DiagnosticEntry(DateTimeOffset.UtcNow, 0, "unauthorized"));
        File.WriteAllText(path, line + "\n{broken\n");
        int loads = 0;
        using var ring = new DiagnosticsRing(() => { Interlocked.Increment(ref loads); return (temp.Path, Path.GetDirectoryName(temp.Path)!); }, TimeProvider.System);
        ring.Record("stateUnavailable");
        await Until(() => loads >= 2);
        Assert.Contains(ring.Read(), e => e.Cause == "unauthorized");
        await Until(() => File.ReadAllText(path).Contains("stateUnavailable"));
        Assert.Equal(2, File.ReadAllLines(path).Length);
    }
}
