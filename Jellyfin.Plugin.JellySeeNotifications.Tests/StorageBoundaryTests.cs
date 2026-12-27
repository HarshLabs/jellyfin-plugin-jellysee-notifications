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

    [Fact] public void LargeReplayAndCompactionExtendTheBaseDeadline()
    {
        using var temp = new TempDirectory();
        using (var journal = new Journal(temp.Path))
        {
            FillRecovery(journal, 50000);
            journal.Compact();
        }
        using var reopened = new Journal(temp.Path, Path.GetDirectoryName(temp.Path), default, TimeSpan.FromMilliseconds(100));
        Assert.Equal(50000, reopened.State.Index.Count);
        reopened.Compact();
    }

    [Fact] public void FullOutboxAndLargeRecoveryCompactAndDrain()
    {
        using var temp = new TempDirectory();
        string[] audience = Enumerable.Range(1, Wire.MaxUsers).Select(i => i.ToString("x16")).ToArray();
        using (var journal = new Journal(temp.Path, Path.GetDirectoryName(temp.Path), default, TimeSpan.FromSeconds(60)))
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
