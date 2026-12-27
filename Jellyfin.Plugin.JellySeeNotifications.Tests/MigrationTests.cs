using Jellyfin.Plugin.JellySeeNotifications.Core;
using Xunit;
using static Jellyfin.Plugin.JellySeeNotifications.Tests.ProtocolTests;

namespace Jellyfin.Plugin.JellySeeNotifications.Tests;

public sealed partial class ReliabilityTests
{
    [Theory, InlineData(true), InlineData(false)]
    public void DamagedMarkerNeverReplacesNewerState(bool missing)
    {
        using var temp = new TempDirectory();
        Seed(temp.Path, 1000000, binding: true, outbox: true);
        string marker = Path.Combine(temp.Path, "v6", "migration.complete");
        if (missing) File.Delete(marker);
        else File.WriteAllBytes(marker, []);
        using var reopened = new Journal(temp.Path, Path.GetDirectoryName(temp.Path), default, TimeSpan.FromSeconds(3), versioned: true);
        Assert.Single(reopened.State.Notices);
        Assert.Equal("live", reopened.State.Notices[Id(100)].Origin);
        Assert.Single(reopened.State.Bindings);
        Assert.True(new FileInfo(marker).Length > 0);
    }

    [Fact] public void SnapshotLossSavesDependentJournal()
    {
        using var temp = new TempDirectory();
        using (var journal = new Journal(temp.Path))
        {
            journal.Commit(new Change { Kind = "health", Health = new(1) });
            journal.Compact();
            journal.Commit(new Change { Kind = "notice", Notice = Event(1) });
        }
        string log = Path.Combine(temp.Path, "journal.ndjson");
        byte[] original = File.ReadAllBytes(log);
        File.WriteAllText(Path.Combine(temp.Path, "snapshot.bin"), "broken");
        using var reopened = new Journal(temp.Path);
        Assert.True(reopened.RecoveredCorruption);
        Assert.Empty(reopened.State.Notices);
        Assert.Equal(original, File.ReadAllBytes(log + ".corrupt"));
    }
    [Fact] public void FinishExactLegacySnapshotCopyWithMissingJournal()
    {
        using var temp = new TempDirectory();
        using (var j = new Journal(temp.Path))
        {
            j.Commit(new Change { Kind = "health", Health = new(7) });
            j.Compact();
            j.Commit(new Change { Kind = "notice", Notice = Event(1) });
        }
        var current = Directory.CreateDirectory(Path.Combine(temp.Path, "v6"));
        File.Copy(Path.Combine(temp.Path, "snapshot.bin"), Path.Combine(current.FullName, "snapshot.bin"));
        using var resumed = new Journal(temp.Path, Path.GetDirectoryName(temp.Path), default, TimeSpan.FromSeconds(5), versioned: true);
        Assert.Equal(7, resumed.State.Health.Dropped);
        Assert.Equal("recovery", Assert.Single(resumed.State.Notices.Values).Origin);
    }

    [Fact] public async Task RenamePersistsRoutesBeforeBulkReplay()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        long now = clock.GetUtcNow().ToUnixTimeSeconds();
        string setup = Identity.Hash("fixture");
        var first = FixtureLibrary(now) with { Locations = [Identity.Hash("movies")] };
        using (var j = new Journal(temp.Path, Path.GetDirectoryName(temp.Path), default, TimeSpan.FromSeconds(5), versioned: true))
        {
            j.Commit(new Change { Kind = "library", Library = first });
            using var lanes = new LibraryLanes(new CompatFake(), "key", clock);
            var e = new Engine(j, lanes, "key");
            for (int i = 1; i <= 201; i++)
            {
                e.Index(MovieTitle(i));
                e.Remove(Id(i), Id(1000 + i), now, setup);
            }
        }
        var fake = new CompatFake { Libraries = [first with { DirectoryKey = Identity.Hash("renamed"), Id = Id(9) }] };
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake,
            send: (r, _) => Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)));
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(9)));
            clock.Advance(TimeSpan.FromSeconds(610));
            await Pump(clock, () => SentEvents(h).Any());
            Assert.Equal("rmbulk", SentEvents(h).First().GetProperty("op").GetString());
        }
        finally { await h.Service.StopAsync(default); }
        string dir = Path.Combine(temp.Path, "v6");
        using (var j = new Journal(dir)) j.Commit(new Change { Kind = "health", Health = new(42) });
        // The old reader reroutes only the index. It needs explicit removal
        // notices for the new library before applying the bulk transaction.
        var log = File.ReadAllLines(Path.Combine(dir, "journal.ndjson"));
        var routed = new HashSet<string>();
        foreach (string line in log.TakeWhile(line => !line.Contains("rmbulk", StringComparison.Ordinal)))
        {
            using var envelope = System.Text.Json.JsonDocument.Parse(line);
            using var payload = System.Text.Json.JsonDocument.Parse(envelope.RootElement.GetProperty("Payload").GetString()!);
            foreach (var change in payload.RootElement.GetProperty("Changes").EnumerateArray())
                if (change.TryGetProperty("Notice", out var n) && n.GetProperty("Stage").GetString() == "pendingRemove" &&
                    n.GetProperty("Folders")[0].GetString() == Id(9)) routed.Add(n.GetProperty("Id").GetString()!);
        }
        Assert.Equal(201, routed.Count);
    }
}
