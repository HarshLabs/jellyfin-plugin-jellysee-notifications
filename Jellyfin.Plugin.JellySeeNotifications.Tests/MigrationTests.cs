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
}
