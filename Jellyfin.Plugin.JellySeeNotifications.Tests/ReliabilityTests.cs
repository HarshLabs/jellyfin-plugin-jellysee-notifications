using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Data.Events;
using Jellyfin.Database.Implementations.Enums;
using User = Jellyfin.Database.Implementations.Entities.User;
using Jellyfin.Plugin.JellySeeNotifications.Core;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Xunit;
using static Jellyfin.Plugin.JellySeeNotifications.Tests.ProtocolTests;

namespace Jellyfin.Plugin.JellySeeNotifications.Tests;

public sealed partial class ReliabilityTests
{
    private const string Setup = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string UserHash = "1234567890abcdef";
    private sealed class Model : INotificationLibrary
    {
        internal readonly Dictionary<string, ItemSnapshot> Items = new(StringComparer.Ordinal);
        internal bool ReadPending;
        internal int ReadCalls;
        public bool ScanRunning { get; set; }
        internal void Add(int id, string? digest = null, string? folder = null) => Items[Id(id)] = new(new(Id(id), "Movie", [folder ?? Id(8)], digest, 0, 0), true, null);
        public ItemSnapshot? Read(string id, long queuedAt, long now) { ReadCalls++; return ReadPending ? throw new LibraryPendingException() : Items.GetValueOrDefault(id); }
        public string[] Audience(string? id, string[] folders, long now) =>
            id is null || Items.ContainsKey(id) ? [UserHash] : [];
    }
    private static void Bound(Journal j, string profile = "profile") => j.Commit(new Change { Kind = "binding", Binding = new(Id(999), profile, UserHash, Setup) });

    [Theory] [InlineData(null)] [InlineData("aaaaaaaaaaaaaaaa")]
    public void SameIdScanFlapAlertsOnceAndCancelsRemovalRegardlessOfDigest(string? digest)
    {
        using var temp = new TempDirectory();
        var m = new Model(); m.Add(1, digest); long now = 1000;
        using (var j = new Journal(temp.Path))
        {
            var e = new Engine(j, m, "key"); e.QueueAdd(Id(1), "Movie", Id(100), now, Setup); e.AdvanceAdds(now, _ => { });
            Assert.False(Assert.Single(j.State.Notices.Values).Quiet); e.Acknowledge([Id(100)], now);
        }
        // Durable history must survive a worker/process restart.
        using var reopened = new Journal(temp.Path); var engine = new Engine(reopened, m, "key");
        for (int scan = 1; scan <= 3; scan++)
        {
            now += 300; engine.Remove(Id(1), Id(200 + scan), now, Setup);
            m.Add(1, scan % 2 == 0 ? digest : null);
            engine.QueueAdd(Id(1), "Movie", Id(300 + scan), now + 1, Setup); engine.AdvanceAdds(now + 1, _ => { });
            engine.AdvanceRemovals(now + 601, _ => { });
            Assert.DoesNotContain(reopened.State.Notices.Values, n => n.Op == "rm");
            Assert.True(Assert.Single(reopened.State.Notices.Values).Quiet);
            engine.Acknowledge([Id(300 + scan)], now + 601);
        }
        Assert.Empty(reopened.State.Recoveries); // Flaps must not create a recovery summary either.
        engine.Remove(Id(1), Id(500), now + 700, Setup); m.Add(2);
        engine.QueueAdd(Id(2), "Movie", Id(501), now + 701, Setup); engine.AdvanceAdds(now + 701, _ => { });
        Assert.False(reopened.State.Notices[Id(501)].Quiet);
    }

    [Theory] [InlineData(false, null)] [InlineData(true, null)]
    [InlineData(false, "aaaaaaaaaaaaaaaa")] [InlineData(true, "aaaaaaaaaaaaaaaa")]
    public void FlapBeforeOriginalAcknowledgementPreservesOneOriginalAlertAcrossRestart(bool ready, string? digest)
    {
        using var temp = new TempDirectory(); var m = new Model(); m.Add(1, digest);
        m.Items[Id(1)] = m.Items[Id(1)] with { Ready = ready };
        using (var j = new Journal(temp.Path))
        {
            var e = new Engine(j, m, "key"); e.QueueAdd(Id(1), "Movie", Id(100), 1000, Setup);
            e.AdvanceAdds(1001, _ => { }); e.Remove(Id(1), Id(101), 1002, Setup); j.Compact();
        }
        using var reopened = new Journal(temp.Path); var resumed = new Engine(reopened, m, "key");
        resumed.QueueAdd(Id(1), "Movie", Id(102), 1003, Setup); resumed.AdvanceAdds(1004, _ => { }); resumed.AdvanceRemovals(1700, _ => { });
        var original = Assert.Single(reopened.State.Notices.Values, n => n.EventId == Id(100));
        Assert.Equal(2, reopened.State.Notices.Count); Assert.True(reopened.State.Notices[Id(102)].Quiet);
        Assert.Equal(1, original.Life); Assert.Equal(1, reopened.State.Notices[Id(102)].Life);
        Assert.Equal(Id(100), original.EventId); Assert.Equal(1000, original.FirstSeenAt); Assert.Equal("outbox", original.Stage); Assert.False(original.Quiet);
        resumed.Acknowledge([Id(100)], 1701);
        resumed.Remove(Id(1), Id(103), 1702, Setup); resumed.QueueAdd(Id(1), "Movie", Id(104), 1703, Setup); resumed.AdvanceAdds(1704, _ => { });
        Assert.True(Assert.Single(reopened.State.Notices.Values).Quiet);
    }

    [Fact] public void RepeatedRemovalBeforeFirstReaddReadPreservesOriginalAcrossRestart()
    {
        using var temp = new TempDirectory(); var m = new Model(); m.Add(1);
        using (var j = new Journal(temp.Path))
        {
            var e = new Engine(j, m, "key"); e.QueueAdd(Id(1), "Movie", Id(100), 1000, Setup); e.AdvanceAdds(1001, _ => { });
            e.Remove(Id(1), Id(101), 1002, Setup); e.QueueAdd(Id(1), "Movie", Id(199), 1100, Setup); e.Remove(Id(1), Id(102), 1101, Setup); j.Compact();
        }
        using var restored = new Journal(temp.Path); var resumed = new Engine(restored, m, "key");
        resumed.QueueAdd(Id(1), "Movie", Id(103), 1102, Setup); resumed.AdvanceAdds(1103, _ => { });
        Assert.False(restored.State.Notices[Id(100)].Quiet); Assert.Equal(1000, restored.State.Notices[Id(100)].FirstSeenAt);
        Assert.True(restored.State.Notices[Id(103)].Quiet);
    }

    [Fact] public void InterruptedRestoredPairReplaysBothOriginalAndQuietHint()
    {
        using var temp = new TempDirectory(); using var crash = new TempDirectory(); var m = new Model(); m.Add(1);
        using (var j = new Journal(temp.Path))
        {
            var e = new Engine(j, m, "key"); e.QueueAdd(Id(1), "Movie", Id(100), 1000, Setup); e.AdvanceAdds(1001, _ => { });
            e.Remove(Id(1), Id(101), 1002, Setup); e.AdvanceRemovals(1602, _ => { }); e.Acknowledge([Id(101)], 1603);
        }
        using (var j = new Journal(temp.Path)) new Engine(j, m, "key").QueueAdd(Id(1), "Movie", Id(102), 1604, Setup);
        byte[] log = File.ReadAllBytes(Path.Combine(temp.Path, "journal.ndjson"));
        int previousNewline = Array.LastIndexOf(log, (byte)'\n', log.Length - 2);
        File.WriteAllBytes(Path.Combine(crash.Path, "journal.ndjson"), log[..(previousNewline + 1 + (log.Length - previousNewline - 1) / 2)]);
        using var resumed = new Journal(crash.Path); var engine = new Engine(resumed, m, "key");
        engine.QueueAdd(Id(1), "Movie", Id(102), 1604, Setup); engine.AdvanceAdds(1605, _ => { });
        Assert.Equal(2, resumed.State.Notices.Count); Assert.False(resumed.State.Notices[Id(100)].Quiet); Assert.True(resumed.State.Notices[Id(102)].Quiet);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public void RestoredAddKeepsClockFenceAndHonorsFoldedCallback(bool folded)
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model(); m.Add(1); Bound(j);
        var e = new Engine(j, m, "key"); e.QueueAdd(Id(1), "Movie", Id(100), 1000, Setup); e.AdvanceAdds(1001, _ => { });
        long sequence = j.State.Notices[Id(100)].EnqueuedSeq; e.Remove(Id(1), Id(101), 1002, Setup);
        if (!folded) j.Commit(new Change { Kind = "health", Health = j.State.Health with { QuietThroughSeq = j.State.Seq } });
        e.QueueAdd(Id(1), "Movie", Id(102), 1100, Setup, folded: folded); e.AdvanceAdds(1101, _ => { });
        var restored = j.State.Notices[Id(100)]; Assert.Equal(sequence, restored.EnqueuedSeq); Assert.True(restored.Quiet); Assert.True(restored.Folded);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public void PendingCallbackHoldsRemovalBeforeItsFirstMetadataRead(bool quiet)
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model(); m.Add(1);
        var e = new Engine(j, m, "key"); e.Index(m.Items[Id(1)].Title); e.Remove(Id(1), Id(100), 1000, Setup, quiet: quiet);
        e.QueueAdd(Id(1), "Movie", Id(199), 1500, Setup); m.ReadPending = true;
        e.AdvanceRemovals(1601, _ => { }); Assert.Equal("pendingRemove", j.State.Notices[Id(100)].Stage);
        e.Remove(Id(1), Id(101), 1602, Setup); e.AdvanceRemovals(2203, _ => { });
        var final = Assert.Single(j.State.Notices.Values); Assert.Equal(Id(101), final.EventId); Assert.Equal("outbox", final.Stage); Assert.False(final.Quiet);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public void RestartResumesPendingCallbackBeforeItsFirstMetadataRead(bool present)
    {
        using var temp = new TempDirectory(); var m = new Model(); m.Add(1);
        using (var j = new Journal(temp.Path))
        {
            var e = new Engine(j, m, "key"); e.Index(m.Items[Id(1)].Title); e.Remove(Id(1), Id(100), 1000, Setup);
            e.QueueAdd(Id(1), "Movie", Id(199), 1001, Setup); j.Compact();
        }
        if (!present) m.Items.Remove(Id(1));
        using var resumed = new Journal(temp.Path); var engine = new Engine(resumed, m, "key"); engine.AdvanceAdds(1601, _ => { }); engine.AdvanceRemovals(1601, _ => { });
        var notice = Assert.Single(resumed.State.Notices.Values); Assert.Equal("outbox", notice.Stage);
        Assert.Equal(present ? "add" : "rm", notice.Op); if (present) Assert.True(notice.Quiet);
    }

    [Theory] [InlineData("live", false)] [InlineData("recovery", false)] [InlineData("live", true)]
    public void CallbackAdmissionDoesNotReadMetadata(string origin, bool folded)
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model(); m.Add(1);
        var e = new Engine(j, m, "key"); e.QueueAdd(Id(1), "Movie", Id(100), 1000, Setup, origin, folded, [Id(8)]);
        Assert.Equal(0, m.ReadCalls);
        Assert.Equal("pendingAdd", j.State.Notices[Id(100)].Stage);
        e.AdvanceAdds(1001, _ => { }); Assert.Equal(1, m.ReadCalls);
    }

    [Fact] public void MaximumReceiptCoverageFitsAtomicOriginalAndRepairAndSnapshot()
    {
        using var temp = new TempDirectory(); var m = new Model();
        string[] coverage = Enumerable.Range(1, 2000).Select(Id).ToArray();
        using (var j = new Journal(temp.Path))
        {
            var e = new Engine(j, m, "key");
            e.QueueAdd(Id(1), "Movie", Id(100), 1000, Setup, receiptCoverage: coverage);
            e.Remove(Id(1), Id(101), 1001, Setup);
            e.QueueAdd(Id(1), "Movie", Id(102), 1002, Setup, receiptCoverage: coverage); j.Compact();
        }
        using var resumed = new Journal(temp.Path);
        Assert.False(resumed.RecoveredCorruption); Assert.Equal(2, resumed.State.Notices.Count);
        Assert.Single(resumed.State.Coverages);
        Assert.All(resumed.State.Notices.Values, n => Assert.Equal(coverage, resumed.State.Coverages[n.CoverageId!].Folders));
    }

    [Fact] public void MaximumPendingAndTombstoneWorkSharesCoverageAndCompactsAcrossRestart()
    {
        using var temp = new TempDirectory(); var m = new Model(); string proof;
        using (var j = new Journal(temp.Path))
        {
            var e = new Engine(j, m, "key");
            e.QueueAdd(Id(1), "Movie", Id(10001), 1000, Setup, receiptCoverage: Enumerable.Range(1, 2000).Select(Id).ToArray());
            var template = j.State.Notices[Id(10001)]; proof = template.CoverageId!;
            foreach (var chunk in Enumerable.Range(2, State.Capacity - 1).Chunk(100))
                j.Commit(chunk.Select(i => new Change { Kind = "notice", Notice = template with { Id = Id(i), EventId = Id(10000 + i) } }).ToArray());
            j.Compact();
        }
        using (var j = new Journal(temp.Path))
        {
            Assert.False(j.RecoveredCorruption); Assert.Equal(State.Capacity, j.State.Notices.Count); Assert.Single(j.State.Coverages);
            Assert.True(j.DiskBytes < 10 * 1024 * 1024);
            foreach (var chunk in j.State.Notices.Values.ToArray().Chunk(100))
                j.Commit(chunk.SelectMany(n => new Change[] {
                    new() { Kind = "remove", Tombstone = new(n.Id!, j.State.Seq + 1, 1001, 1, new(n.EventId, n.FirstSeenAt, n.SetupHash, n.OutageId, n.EnqueuedSeq, n.CoverageId)) },
                    new() { Kind = "retire", Key = n.EventId } }).ToArray());
            j.Compact();
        }
        using var resumed = new Journal(temp.Path);
        Assert.False(resumed.RecoveredCorruption); Assert.Empty(resumed.State.Notices); Assert.Equal(State.Capacity, resumed.State.Tombstones.Count);
        Assert.Single(resumed.State.Coverages); Assert.True(resumed.DiskBytes < 10 * 1024 * 1024);
        Assert.All(resumed.State.Tombstones.Values, t => Assert.Equal(proof, t.UnannouncedAdd!.CoverageId));
    }

    [Theory]
    [InlineData("live", false, false)] [InlineData("live", false, true)] [InlineData("live", true, false)] [InlineData("live", true, true)]
    [InlineData("recovery", false, false)] [InlineData("recovery", false, true)] [InlineData("recovery", true, false)] [InlineData("recovery", true, true)]
    public void UncoveredCallbacksResolveMovesBeforeQualifyingAnElapsedOutage(string origin, bool scanning, bool removed)
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model { ScanRunning = scanning };
        m.Add(1, "aaaaaaaaaaaaaaaa"); m.Add(2, "aaaaaaaaaaaaaaaa"); Bound(j);
        var e = new Engine(j, m, "key"); e.Index(m.Items[Id(1)].Title); e.BeginRecovery(Setup, 1000);
        e.QueueAdd(Id(2), "Movie", Id(100), 1800, Setup, origin, receiptCoverage: []);
        e.AdvanceAdds(1801, _ => { }); e.AdvanceRecovery(Setup, 1801, false);
        Assert.False(j.State.Recoveries[Setup].HasAddition);
        Assert.DoesNotContain(j.State.Notices.Values, n => n.Op == "summary");
        if (removed) e.Remove(Id(1), Id(101), 1802, Setup, "recovery");
        m.ScanRunning = false;
        e.AdvanceAdds(2401, _ => { }); e.AdvanceRecovery(Setup, 2401, false);
        Assert.Equal(!removed, j.State.Recoveries[Setup].HasAddition);
        Assert.Equal(removed ? 0 : 1, j.State.Notices.Values.Count(n => n.Op == "summary"));
        if (removed) Assert.All(j.State.Notices.Values, n => { Assert.True(n.Quiet); Assert.False(n.Folded); });
    }

    [Fact] public void CoverageBudgetRetainsConservativeWorkAndReclaimsUnreferencedProofs()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var e = new Engine(j, new Model(), "key");
        for (int i = 0; i < State.CoverageFolderCapacity / 2000; i++)
            e.QueueAdd(Id(i + 1), "Movie", Id(10001 + i), 1000, Setup, receiptCoverage: Enumerable.Range(2000 * i + 1, 2000).Select(Id).ToArray());
        string[] next = Enumerable.Range(State.CoverageFolderCapacity + 1, 2000).Select(Id).ToArray();
        e.QueueAdd(Id(999), "Movie", Id(19999), 1001, Setup, receiptCoverage: next);
        Assert.Equal("", j.State.Notices[Id(19999)].CoverageId); Assert.Equal(1, j.State.Health.Dropped);
        var invalid = new CoverageProof(Identity.Hash(string.Concat(next)), next);
        Assert.Throws<InvalidDataException>(() => j.State.Apply(new Change { Kind = "coverage", Coverage = invalid }));
        Assert.Equal(State.CoverageFolderCapacity, j.State.Coverages.Values.Sum(p => p.Folders.Length));
        j.Commit(new Change { Kind = "retire", Key = Id(10001) }, new() { Kind = "retire", Key = Id(19999) });
        e.QueueAdd(Id(999), "Movie", Id(19999), 1002, Setup, receiptCoverage: next);
        Assert.True(j.State.Notices.ContainsKey(Id(19999))); Assert.Equal(1, j.State.Health.Dropped); j.Compact();
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public void UnreadOriginalRetainsReceiptCoverageThroughFlapAndRestart(bool covered)
    {
        using var temp = new TempDirectory(); var m = new Model { ReadPending = true }; m.Add(1, folder: covered ? Id(8) : Id(9));
        long sequence;
        using (var j = new Journal(temp.Path))
        {
            var e = new Engine(j, m, "key");
            e.QueueAdd(Id(1), "Movie", Id(100), 1000, Setup, receiptCoverage: [Id(8)]);
            var pending = j.State.Notices[Id(100)]; sequence = pending.EnqueuedSeq;
            Assert.Equal("live", pending.Origin); Assert.Empty(pending.Folders);
            e.Remove(Id(1), Id(101), 1001, Setup); j.Compact();
        }
        using var resumed = new Journal(temp.Path); var engine = new Engine(resumed, m, "key");
        // C has different coverage: it must not replace A's receipt proof.
        engine.QueueAdd(Id(1), "Movie", Id(102), 1002, Setup, receiptCoverage: [Id(8), Id(9)]);
        var original = resumed.State.Notices[Id(100)];
        Assert.Equal(new[] { Id(8) }, resumed.State.Coverages[original.CoverageId!].Folders); Assert.Equal(1000, original.FirstSeenAt);
        Assert.Equal(sequence, original.EnqueuedSeq); Assert.Equal(Setup, original.SetupHash);
        m.ReadPending = false; engine.AdvanceAdds(1003, _ => { });
        original = resumed.State.Notices[Id(100)];
        Assert.Equal("live", original.Origin); Assert.Equal(!covered, original.Folded);
        Assert.Equal(covered, Rules.Audible(original, 1003));
        Assert.True(resumed.State.Notices[Id(102)].Quiet);
    }

    [Fact] public void MissingReaddReadReleasesItsHeldRemoval()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model(); m.Add(1);
        var e = new Engine(j, m, "key"); e.Index(m.Items[Id(1)].Title); e.Remove(Id(1), Id(100), 1000, Setup);
        e.QueueAdd(Id(1), "Movie", Id(101), 1001, Setup); m.Items.Remove(Id(1));
        e.AdvanceAdds(1002, _ => { }); e.AdvanceRemovals(1601, _ => { });
        var final = Assert.Single(j.State.Notices.Values); Assert.Equal("rm", final.Op); Assert.Equal("outbox", final.Stage);
    }

    [Fact] public void DelayedCallbackReceivedBeforeHoldStillPublishesFreshQuietHint()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model(); m.Add(1);
        var e = new Engine(j, m, "key"); e.QueueAdd(Id(1), "Movie", Id(100), 1000, Setup); e.AdvanceAdds(1001, _ => { });
        e.Remove(Id(1), Id(101), 1002, Setup); e.AdvanceRemovals(1602, _ => { }); e.Acknowledge([Id(101)], 1603);
        // The callback was received at 1500, but its first read completed only after removal delivery.
        e.QueueAdd(Id(1), "Movie", Id(102), 1500, Setup); e.AdvanceAdds(1604, _ => { });
        Assert.True(j.State.Notices[Id(102)].Quiet); Assert.Equal("outbox", j.State.Notices[Id(102)].Stage);
    }

    [Fact] public void ReadyRepairWaitsForOriginalAcknowledgementRegardlessOfReadinessOrder()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model(); m.Add(1);
        var e = new Engine(j, m, "key"); e.QueueAdd(Id(1), "Movie", Id(100), 1000, Setup); e.AdvanceAdds(1001, _ => { });
        e.Remove(Id(1), Id(101), 1002, Setup); e.QueueAdd(Id(1), "Movie", Id(102), 1003, Setup);
        e.Put(j.State.Notices[Id(102)] with { Stage = "outbox", ReadyAt = 1004 });
        Assert.DoesNotContain(e.SubmittableNotices(), n => n.EventId == Id(102));
        e.AdvanceAdds(1005, _ => { }); Assert.DoesNotContain(e.SubmittableNotices(), n => n.EventId == Id(102));
        e.Acknowledge([Id(100)], 1006); Assert.Contains(e.SubmittableNotices(), n => n.EventId == Id(102));
    }

    [Fact] public void LostAddAcknowledgementAndDeliveredRemovalGetFreshQuietMembershipIdentity()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model(); m.Add(1);
        var e = new Engine(j, m, "key"); e.QueueAdd(Id(1), "Movie", Id(100), 1000, Setup); e.AdvanceAdds(1001, _ => { });
        // Relay accepted e=100, but its acknowledgement was lost. The held removal later drains.
        e.Remove(Id(1), Id(101), 1002, Setup); e.AdvanceRemovals(1602, _ => { }); e.Acknowledge([Id(101)], 1603);
        e.QueueAdd(Id(1), "Movie", Id(102), 1604, Setup); e.AdvanceAdds(1605, _ => { });
        Assert.Equal(2, j.State.Notices.Count);
        Assert.False(j.State.Notices[Id(100)].Quiet); Assert.Equal(1000, j.State.Notices[Id(100)].FirstSeenAt);
        Assert.True(j.State.Notices[Id(102)].Quiet); Assert.Equal("outbox", j.State.Notices[Id(102)].Stage);
    }

    [Fact] public void RestoredOriginalKeepsOutageAssignmentAfterSummaryAcknowledgement()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model(); m.Add(1); Bound(j);
        var e = new Engine(j, m, "key"); e.QueueAdd(Id(1), "Movie", Id(100), 1000, Setup); e.AdvanceAdds(2801, _ => { });
        string outage = j.State.Notices[Id(100)].OutageId!; e.AdvanceRecovery(Setup, 2802, true);
        string summary = Assert.Single(j.State.Notices.Values, n => n.Op == "summary").EventId;
        e.Remove(Id(1), Id(101), 2803, Setup); e.Acknowledge([summary], 2804);
        e.QueueAdd(Id(1), "Movie", Id(102), 2805, Setup); e.AdvanceAdds(2806, _ => { }); e.AdvanceRecovery(Setup, 2807, true);
        Assert.Equal(outage, j.State.Notices[Id(100)].OutageId); Assert.Equal(outage, j.State.Recoveries[Setup].Id);
        Assert.DoesNotContain(j.State.Notices.Values, n => n.Op == "summary");
    }

    [Fact] public void SameIdReaddDoesNotWaitForMetadataPastRemovalHold()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model(); m.Add(1);
        var e = new Engine(j, m, "key"); e.Index(m.Items[Id(1)].Title); e.Remove(Id(1), Id(100), 1000, Setup);
        m.Items[Id(1)] = m.Items[Id(1)] with { Ready = false };
        e.QueueAdd(Id(1), "Movie", Id(101), 1001, Setup); e.AdvanceAdds(1002, _ => { }); e.AdvanceRemovals(1601, _ => { });
        var added = Assert.Single(j.State.Notices.Values); Assert.Equal("add", added.Op); Assert.True(added.Quiet);
    }

    [Fact] public void BulkWindowExcludesPendingSameIdReadWithoutDelayingUnrelatedRemovals()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model(); var e = new Engine(j, m, "key");
        for (int i = 1; i <= 202; i++) { m.Add(i); e.Index(m.Items[Id(i)].Title); e.Remove(Id(i), Id(1000 + i), 1000, Setup); }
        e.QueueAdd(Id(1), "Movie", Id(2000), 1001, Setup); m.ReadPending = true;
        e.AdvanceAdds(1002, _ => { }); e.AdvanceRemovals(1601, _ => { });
        var bulk = Assert.Single(j.State.Notices.Values, n => n.Op == "rmbulk"); Assert.Equal(201, bulk.Count); Assert.False(bulk.Quiet);
        e.AdvanceRemovals(2801, _ => { });
        Assert.Equal(bulk.EventId, Assert.Single(j.State.Notices.Values, n => n.Op == "rmbulk").EventId);
        m.ReadPending = false; e.AdvanceAdds(2802, _ => { }); e.AdvanceRemovals(2803, _ => { });
        Assert.Contains(j.State.Notices.Values, n => n.Op == "add" && n.Quiet);
    }

    [Fact] public void PendingSameIdReadHoldsRemovalButFinalDeleteStillDelivers()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model(); m.Add(1);
        var e = new Engine(j, m, "key"); e.Index(m.Items[Id(1)].Title); e.Remove(Id(1), Id(100), 1000, Setup);
        e.QueueAdd(Id(1), "Movie", Id(101), 1001, Setup); m.ReadPending = true;
        e.AdvanceAdds(1002, _ => { }); e.AdvanceRemovals(1601, _ => { });
        Assert.DoesNotContain(j.State.Notices.Values, n => n.Op == "rm" && n.Stage == "outbox");
        e.Remove(Id(1), Id(102), 1602, Setup); m.Items.Remove(Id(1)); e.AdvanceRemovals(2203, _ => { });
        var final = Assert.Single(j.State.Notices.Values); Assert.Equal("rm", final.Op); Assert.Equal("outbox", final.Stage); Assert.False(final.Quiet);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public void RemoveAddRemovePreservesFinalRemovalWhileReplacementIsPending(bool unready)
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model(); m.Add(1);
        var e = new Engine(j, m, "key"); e.Index(m.Items[Id(1)].Title); e.Remove(Id(1), Id(100), 1000, Setup);
        e.QueueAdd(Id(1), "Movie", Id(101), 1001, Setup);
        if (unready)
        {
            m.Items[Id(1)] = m.Items[Id(1)] with { Ready = false }; e.AdvanceAdds(1002, _ => { });
        }
        e.Remove(Id(1), Id(102), 1003, Setup); m.Items.Remove(Id(1)); e.AdvanceRemovals(1700, _ => { });
        var final = Assert.Single(j.State.Notices.Values); Assert.Equal("rm", final.Op); Assert.Equal("outbox", final.Stage);
    }

    [Fact] public void SameIdReaddAfter24HoursMayAlertEvenWithoutSweep()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model(); m.Add(1);
        var e = new Engine(j, m, "key"); e.Index(m.Items[Id(1)].Title); e.Remove(Id(1), Id(100), 1000, Setup);
        e.AdvanceRemovals(1600, _ => { }); e.Acknowledge([Id(100)], 1600);
        e.QueueAdd(Id(1), "Movie", Id(101), 1000 + 86400, Setup); e.AdvanceAdds(1000 + 86400, _ => { });
        Assert.False(Assert.Single(j.State.Notices.Values).Quiet);
    }

    [Fact] public void AddCallbackForAnIndexedIdIsQuiet()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model(); m.Add(1);
        var e = new Engine(j, m, "key"); e.Index(m.Items[Id(1)].Title);
        e.QueueAdd(Id(1), "Movie", Id(100), 1000, Setup); e.AdvanceAdds(1000, _ => { });
        Assert.True(Assert.Single(j.State.Notices.Values).Quiet);
    }

    [Fact] public async Task EightDayGap237AdditionsHasOneSummaryAndZeroIndividualAddsIncludingAfterRestart()
    {
        using var temp = new TempDirectory(); var model = new Model();
        string eventId;
        long now = 1000 + 8 * 86400;
        using (var j = new Journal(temp.Path))
        {
            Bound(j); var e = new Engine(j, model, Identity.ServerKey("fixture")); e.BeginRecovery(Setup, now);
            for (int i = 1; i <= 237; i++) { model.Add(i); e.QueueAdd(Id(i), "Movie", Id(1000 + i), now, Setup, "recovery"); }
            e.AdvanceAdds(now + 1, _ => { });
            foreach (var n in j.State.Notices.Values.ToArray()) Assert.Null(e.Prepare(n, now + 2));
            e.AdvanceRecovery(Setup, now + 2, true);
            var summary = Assert.Single(j.State.Notices.Values); Assert.Equal("summary", summary.Op);
            var fake = new CompatFake();
            for (int i = 1; i <= 237; i++) fake.Add(i);
            using var lanes = new LibraryLanes(fake, "key", new Clock());
            var sender = new Engine(j, lanes, Identity.ServerKey("fixture"));
            var fresh = (await sender.Submit(lanes, summary, now + 2))!; Assert.Equal(new[] { UserHash }, fresh.Audience);
            using var json = JsonDocument.Parse(Wire.Encode("fixture", [UserHash], [fresh]));
            Assert.Equal(3, json.RootElement.GetProperty("v").GetInt32());
            Assert.Equal(new[] { "a", "at", "e", "firstSeenAt", "life", "op", "origin", "outageStart", "presentationKey", "profile" }, json.RootElement.GetProperty("events")[0].EnumerateObject().Select(p => p.Name).Order());
            eventId = summary.EventId; j.Compact();
        }
        using var reopened = new Journal(temp.Path); var resumed = new Engine(reopened, model, Identity.ServerKey("fixture"));
        resumed.BeginRecovery(Setup, now + 300); resumed.AdvanceRecovery(Setup, now + 900, true);
        Assert.Equal(eventId, Assert.Single(reopened.State.Notices.Values).EventId);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public void EmptyAndRemovalsOnlyRecoveryStaysSilent(bool removal)
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model(); m.Add(1); Bound(j);
        var e = new Engine(j, m, "key"); e.BeginRecovery(Setup, 1000);
        if (removal) { e.Index(m.Items[Id(1)].Title); e.Remove(Id(1), Id(100), 1001, Setup, "recovery"); e.AdvanceRemovals(1700, _ => { }); }
        e.AdvanceRecovery(Setup, 1701, true);
        Assert.DoesNotContain(j.State.Notices.Values, n => n.Op == "summary");
        Assert.All(j.State.Notices.Values, n => Assert.True(e.Prepare(n, 1701)!.Quiet));
    }

    [Fact] public void FirstAdditionAfterCutoffEmitsOnceAcrossLibrariesAndCrash()
    {
        using var temp = new TempDirectory(); var m = new Model(); m.Add(1); m.Add(2, folder: Id(9)); string outage;
        using (var j = new Journal(temp.Path))
        {
            Bound(j); var e = new Engine(j, m, "key"); outage = e.BeginRecovery(Setup, 1000).Id;
            e.AdvanceRecovery(Setup, 1700, false); Assert.Empty(j.State.Notices);
            e.QueueAdd(Id(1), "Movie", Id(100), 1800, Setup, "recovery"); e.AdvanceAdds(1801, _ => { }); e.AdvanceRecovery(Setup, 1801, false);
            Assert.Single(j.State.Notices.Values, n => n.Op == "summary");
        }
        using var restored = new Journal(temp.Path); var engine = new Engine(restored, m, "key");
        Assert.Equal(outage, engine.BeginRecovery(Setup, 1802).Id);
        engine.QueueAdd(Id(2), "Movie", Id(101), 1900, Setup, "recovery"); engine.AdvanceAdds(2000, _ => { }); engine.AdvanceRecovery(Setup, 2000, true);
        Assert.Single(restored.State.Notices.Values, n => n.Op == "summary");
    }

    [Fact] public void LateRecoveryWorkStaysInItsOutageButNewRecoveryAfterCompletionStartsAnother()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model();
        m.Add(1); m.Add(2); m.Add(3); Bound(j); var e = new Engine(j, m, "key");
        string old = e.BeginRecovery(Setup, 1000).Id;
        e.QueueAdd(Id(1), "Movie", Id(100), 1001, Setup, "recovery"); e.AdvanceAdds(1700, _ => { }); e.AdvanceRecovery(Setup, 1700, false);
        e.Acknowledge(j.State.Notices.Values.Where(n => n.Op == "summary").Select(n => n.EventId).ToHashSet(), 1701);
        e.QueueAdd(Id(2), "Movie", Id(101), 1800, Setup, "recovery"); e.AdvanceAdds(1801, _ => { }); e.AdvanceRecovery(Setup, 1801, true);
        e.AdvanceAdds(1802, _ => { });
        foreach (var n in j.State.Notices.Values.ToArray()) Assert.Null(e.Prepare(n, 1803));
        e.AdvanceRecovery(Setup, 1804, true); Assert.Empty(j.State.Notices); Assert.Equal(old, j.State.Recoveries[Setup].Id);
        e.QueueAdd(Id(3), "Movie", Id(102), 1900, Setup, "recovery"); e.AdvanceAdds(1901, _ => { });
        Assert.Null(e.Prepare(j.State.Notices[Id(102)], 1902)); e.AdvanceRecovery(Setup, 1903, true);
        Assert.NotEqual(old, Assert.Single(j.State.Notices.Values).OutageId);
    }

    [Fact] public async Task SummaryAudienceIsCurrentOnEveryRetryAndUnknownDefers()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path);
        var fake = new CompatFake(); fake.Add(2); Bound(j);
        using var lanes = new LibraryLanes(fake, "key", new Clock());
        var e = new Engine(j, lanes, "key");
        e.QueueAdd(Id(2), "Movie", Id(100), 1001, Setup, "recovery");
        await e.Advance(1002); e.AdvanceRecovery(Setup, 1002, true);
        var n = Assert.Single(j.State.Notices.Values, n => n.Op == "summary");
        Assert.NotEmpty((await e.Submit(lanes, n, 1003))!.Audience);
        fake.AudienceAllowed = false;
        Assert.Empty((await e.Submit(lanes, n, 1004))!.Audience);
        fake.AudienceAllowed = true; fake.Failure = "audience";
        await Assert.ThrowsAsync<IOException>(() => e.Submit(lanes, n, 1005));
        fake.Failure = null;
        var fresh = (await e.Submit(lanes, n, 1006))!;
        Assert.Equal(n.EventId, fresh.EventId); Assert.Equal(n.FirstSeenAt, fresh.FirstSeenAt);
        Assert.NotEmpty(fresh.Audience);
    }

    [Fact] public async Task SummaryEvaluationMakesProgressBeyondTheBoundedAudienceCache()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path);
        var fake = new CompatFake(); Bound(j);
        using var lanes = new LibraryLanes(fake, "key", new Clock());
        var e = new Engine(j, lanes, "key");
        FillRecovery(j, 2050);
        for (int i = 1; i <= 2050; i++) fake.Add(i);
        e.AdvanceRecovery(Setup, 1002, true);
        var n = Assert.Single(j.State.Notices.Values);
        var result = await e.Submit(lanes, n, 1003);
        Assert.Equal(new[] { UserHash }, result!.Audience);
        Assert.Equal(2051, fake.AudienceCalls);
    }

    [Fact] public void ANewExpiredLiveOutageDoesNotReuseAnAlreadyDrainedSummary()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model(); m.Add(1); Bound(j);
        var e = new Engine(j, m, "key"); var old = e.BeginRecovery(Setup, 1000);
        j.Commit(new Change { Kind = "recovery", Recovery = old with { Complete = true, Emitted = true, HasAddition = true } }, new() { Kind = "recoveryItem", RecoveryItem = new(Id(1), old.Id, Setup) });
        e.Put(Event(100) with { Id = Id(1), SetupHash = Setup, QueuedAt = 10000, At = 10000, Audience = [UserHash] });
        Assert.Null(e.Prepare(j.State.Notices[Id(100)], 14000)); e.AdvanceRecovery(Setup, 14001, true);
        var summary = Assert.Single(j.State.Notices.Values); Assert.Equal("summary", summary.Op); Assert.NotEqual(old.Id, summary.OutageId);
        Assert.Equal(Identity.PresentationKey("key", "profile"), summary.PresentationKey);
        Assert.Equal(summary.OutageId, Assert.Single(j.State.RecoveryItems.Values).OutageId);
    }

    [Fact] public void TwelveHourOldLiveOutboxFoldsAndNeverRefreshesFirstSeen()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model(); m.Add(1); Bound(j);
        var e = new Engine(j, m, "key"); e.QueueAdd(Id(1), "Movie", Id(100), 1000, Setup); e.AdvanceAdds(1001, _ => { });
        var n = j.State.Notices[Id(100)]; Assert.Equal(1000, n.FirstSeenAt); Assert.NotNull(e.Prepare(n, 1002));
        Assert.Null(e.Prepare(n, 1000 + 12 * 3600)); e.AdvanceRecovery(Setup, 50000, true);
        Assert.Equal("summary", Assert.Single(j.State.Notices.Values).Op);
    }

    [Theory] [InlineData(true, false)] [InlineData(false, false)] [InlineData(true, true)] [InlineData(false, true)]
    public void ObservedMoveIsQuietInBothOrdersIncludingDifferentFolders(bool removeFirst, bool recovery)
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model(); m.Add(1, "1234567890abcdef"); m.Add(2, "1234567890abcdef", Id(9));
        var e = new Engine(j, m, "key"); e.Index(m.Items[Id(1)].Title);
        string origin = recovery ? "recovery" : "live"; if (recovery) { Bound(j); e.BeginRecovery(Setup, 1000); }
        if (removeFirst) e.Remove(Id(1), Id(100), 1000, Setup, origin);
        e.QueueAdd(Id(2), "Movie", Id(101), 1001, Setup, origin); e.AdvanceAdds(1002, _ => { });
        if (!removeFirst) { Assert.Equal("pendingAdd", j.State.Notices[Id(101)].Stage); e.Remove(Id(1), Id(100), 1003, Setup, origin); e.AdvanceAdds(1004, _ => { }); }
        e.AdvanceRemovals(1700, _ => { }); if (recovery) e.AdvanceRecovery(Setup, 1701, true);
        Assert.DoesNotContain(j.State.Notices.Values, n => n.Op == "summary");
        Assert.All(j.State.Notices.Values, n => Assert.True(n.Quiet)); Assert.DoesNotContain(j.State.Notices.Values, n => Rules.Audible(n, 1700));
        Assert.Contains(Id(2), j.State.Index.Keys); Assert.DoesNotContain(Id(1), j.State.Index.Keys);
    }

    [Fact] public void RecoveryMoveDiscoveredBeforeItsDigestIsReadyDoesNotQualifyASummary()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model(); Bound(j);
        m.Add(1, UserHash); m.Add(2); var e = new Engine(j, m, "key"); e.Index(m.Items[Id(1)].Title); e.BeginRecovery(Setup, 1000);
        e.QueueAdd(Id(2), "Movie", Id(100), 1001, Setup, "recovery");
        m.Add(2, UserHash); e.Remove(Id(1), Id(101), 1002, Setup, "recovery"); e.AdvanceAdds(1003, _ => { });
        e.AdvanceRecovery(Setup, 1004, true); Assert.DoesNotContain(j.State.Notices.Values, n => n.Op == "summary");
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public void SecondEditionWithoutRemovalAlertsWhenScanCompletes(bool sameDigest)
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model { ScanRunning = true };
        m.Add(1, "1234567890abcdef"); m.Add(2, sameDigest ? "1234567890abcdef" : "abcdef1234567890");
        var e = new Engine(j, m, "key"); e.Index(m.Items[Id(1)].Title); e.QueueAdd(Id(2), "Movie", Id(100), 1000, Setup); e.AdvanceAdds(1001, _ => { });
        Assert.Equal(sameDigest ? "pendingAdd" : "outbox", j.State.Notices[Id(100)].Stage);
        m.ScanRunning = false; e.AdvanceAdds(1100, _ => { }); Assert.True(Rules.Audible(j.State.Notices[Id(100)], 1100));
    }

    [Fact] public void ScanBoundedHoldCannotKeepAnAdditionAudibleBeyondThirtyMinutes()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model { ScanRunning = true }; m.Add(1, UserHash); m.Add(2, UserHash); Bound(j);
        var e = new Engine(j, m, "key"); e.Index(m.Items[Id(1)].Title); e.QueueAdd(Id(2), "Movie", Id(100), 1000, Setup); e.AdvanceAdds(1001, _ => { });
        e.AdvanceAdds(2801, _ => { }); Assert.Null(e.Prepare(j.State.Notices[Id(100)], 2801)); e.AdvanceRecovery(Setup, 2802, true);
        Assert.Single(j.State.Notices.Values, n => n.Op == "summary");
    }

    [Theory] [InlineData("journal")] [InlineData("snapshot")]
    public void VersionedMigrationClassifiesOldNoticesRecoveryAndLeavesDowngradeFilesUnchanged(string layout)
    {
        using var temp = new TempDirectory();
        string fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "legacy-1.0.1-" + layout);
        foreach (string file in Directory.EnumerateFiles(fixture)) File.Copy(file, Path.Combine(temp.Path, Path.GetFileName(file)));
        var original = Directory.EnumerateFiles(temp.Path).ToDictionary(file => Path.GetFileName(file)!, File.ReadAllBytes);
        using (var upgraded = OpenAfterStop(temp.Path))
        {
            Assert.False(upgraded.RecoveredCorruption); var n = Assert.Single(upgraded.State.Notices.Values);
            Assert.Equal("recovery", n.Origin); Assert.Equal(n.QueuedAt, n.FirstSeenAt); Assert.Single(upgraded.State.Index);
            upgraded.Commit(new Change { Kind = "health", Health = new(Dropped: 42) }); upgraded.Compact();
        }
        foreach (var file in original) Assert.Equal(file.Value, File.ReadAllBytes(Path.Combine(temp.Path, file.Key!)));
        using (var downgrade = new Journal(temp.Path))
        { Assert.False(downgrade.RecoveredCorruption); Assert.Single(downgrade.State.Notices); Assert.Single(downgrade.State.Index); Assert.Equal(7, downgrade.State.Health.Dropped); }
        using var reupgrade = OpenAfterStop(temp.Path);
        Assert.False(reupgrade.RecoveredCorruption); Assert.Equal(42, reupgrade.State.Health.Dropped);
    }

    [Theory] [InlineData("ids")] [InlineData("describe")]
    public async Task HungLibraryCallsHaveDeadlinesAndNeverReplaceTheirThread(string op)
    {
        var clock = new Clock(); using var blocked = new ManualResetEventSlim(); var fake = new CompatFake { Block = blocked, BlockOp = op }; fake.Add(1);
        using var lanes = new LibraryLanes(fake, "key", clock);
        if (op == "ids") Assert.Throws<LibraryPendingException>(() => lanes.Ids(Id(8)));
        else Assert.Throws<LibraryPendingException>(() => lanes.Read(Id(1), 1000, 1001));
        await Until(() => Volatile.Read(ref fake.Entered) != 0);
        clock.Advance(TimeSpan.FromSeconds(op == "ids" ? 121 : 16)); Assert.True(lanes.Stuck);
        int thread = fake.ThreadId;
        for (int i = 0; i < 100; i++)
            Assert.Throws<LibraryCallException>(() => op == "ids" ? (object)lanes.Ids(Id(8)) : lanes.Read(Id(1), 1000, 1001));
        Assert.Equal(1, fake.Entered); Assert.Equal(thread, fake.ThreadId);
        if (op == "ids") { ItemSnapshot? item = null; await Poll(() => item = lanes.Read(Id(1), 1000, 1001)); Assert.NotNull(item); }
        clock.Advance(TimeSpan.FromMinutes(30)); Assert.True(lanes.Stalled);
        blocked.Set();
        await Until(() => !lanes.Stuck);
        Assert.Throws<LibraryCallException>(() => op == "ids" ? (object)lanes.Ids(Id(8)) : lanes.Read(Id(1), 1000, 1001));
        await Poll(() => { if (op == "ids") lanes.Ids(Id(8)); else lanes.Read(Id(1), 1000, 1001); });
        Assert.False(lanes.Stuck);
    }

    [Fact] public async Task LaneQueueIsBoundedAndRequestsBehindStuckCallFailFast()
    {
        var clock = new Clock(); using var release = new ManualResetEventSlim(); using var lane = new LibraryLane("fixture", clock);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Throws<LibraryPendingException>(() => lane.Poll("first", () => { entered.TrySetResult(); release.Wait(); return 1; }));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        for (int i = 0; i < 1000; i++) Assert.Throws<LibraryPendingException>(() => lane.Poll("queued" + i, () => 1));
        Assert.InRange(lane.Count, 1, 17); clock.Advance(TimeSpan.FromSeconds(16));
        Assert.Throws<LibraryCallException>(() => lane.Poll("behind", () => 1)); release.Set();
        await Until(() => !lane.Stuck);
        Assert.Throws<LibraryCallException>(() => lane.Poll("first", () => 1));
        await Poll(() => lane.Poll("first", () => 1));
    }

    [Fact] public async Task FinishedTargetedReadsCannotBlockRosterOrUnrelatedLookups()
    {
        using var temp = new TempDirectory(); using var journal = new Journal(temp.Path);
        var clock = new Clock(); using var release = new ManualResetEventSlim();
        var fake = new CompatFake { BlockOp = "describe", Block = release };
        using var lanes = new LibraryLanes(fake, "key", clock);
        var engine = new Engine(journal, lanes, "key");
        await Poll(() => lanes.Users());
        clock.Advance(TimeSpan.FromSeconds(19));
        try
        {
            for (int i = 1; i <= 64; i++)
            {
                release.Reset(); fake.Add(i);
                engine.QueueAdd(Id(i), "Movie", Id(1000 + i), 1000, Setup);
                engine.AdvanceAdds(1000, Assert.Fail, Id(i));
                await Until(() => fake.Entered == i);
                release.Set();
                await lanes.Admins(default); // FIFO barrier, leave the read uncollected
            }
            Assert.Equal(64, lanes.Live.Count);
            clock.Advance(TimeSpan.FromSeconds(2));
            await Poll(() => lanes.Users());
            fake.Add(65);
            await Poll(() => lanes.Read(Id(65), 1002, 1002));
            await Poll(() => lanes.Audience(Id(65), [], 1002));
            Assert.Equal(64, lanes.Live.Count);
            clock.Advance(TimeSpan.FromSeconds(21));
            await Poll(() => lanes.Users());
            Assert.Equal(0, lanes.Live.Count);
        }
        finally { release.Set(); }
    }

    [Fact] public async Task NewLookupsPreserveCompletedResultsAcrossSlices()
    {
        using var lane = new LibraryLane("retention fixture", new Clock()); using var release = new ManualResetEventSlim(); int calls = 0;
        try
        {
            for (int i = 0; i < 64; i++)
            {
                int value = i; release.Reset();
                Assert.Throws<LibraryPendingException>(() => lane.Poll("request-" + value, () => { release.Wait(); Interlocked.Increment(ref calls); return value; }));
                release.Set(); await Until(() => Volatile.Read(ref calls) == value + 1);
            }
            await Poll(() => Assert.Equal(-1, lane.Poll("newcomer", () => { Interlocked.Increment(ref calls); return -1; })));
            Assert.Equal(0, lane.Poll<int>("request-0", () => throw new InvalidOperationException("Must consume the original result")));
            Assert.Equal(65, calls); Assert.Equal(63, lane.Count);
            lane.ForgetAll(); Assert.Equal(0, lane.Count);
        }
        finally { release.Set(); }
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task InvalidatingAnotherItemDoesNotDiscardAnOutstandingResult(bool audience)
    {
        var clock = new Clock(); using var release = new ManualResetEventSlim();
        var fake = new CompatFake { BlockOp = "get", BlockedId = Id(1), Block = release }; fake.Add(1);
        using var lanes = new LibraryLanes(fake, "key", clock);
        object? Read() => audience ? lanes.Audience(Id(1), [], 1000) : lanes.Read(Id(1), 1000, 1000);
        try
        {
            Assert.Throws<LibraryPendingException>(() => Read()); await Until(() => fake.Entered != 0);
            lanes.Invalidate(Id(2)); fake.BlockOp = null; release.Set(); await Poll(() => { _ = Read(); });
            if (audience) Assert.Equal(1, fake.AudienceCalls); else Assert.Single(fake.Reads);
        }
        finally { release.Set(); }
    }

    [Theory] [InlineData(-3600)] [InlineData(3600)]
    public void MonotonicLimiterHealthAndBackoffIgnoreWallClockChanges(int jump)
    {
        var clock = new Clock(); var limiter = new HeartbeatLimiter(clock);
        for (int i = 0; i < 12; i++) Assert.True(limiter.TryAcquire());
        clock.Jump(TimeSpan.FromSeconds(jump)); Assert.False(limiter.TryAcquire());
        var snapshot = new RuntimeSnapshot { ErrorCode = "none", StorageUnavailable = false, ProgressStamp = clock.GetTimestamp(), UncoveredStamp = clock.GetTimestamp() };
        Assert.True(Heartbeat.Healthy(snapshot, clock, false)); clock.Advance(TimeSpan.FromSeconds(301)); Assert.False(Heartbeat.Healthy(snapshot, clock, false));
        clock.Advance(TimeSpan.FromSeconds(3300)); Assert.True(limiter.TryAcquire());
        limiter.Backoff(TimeSpan.FromMinutes(15)); Assert.False(limiter.TryAcquire()); clock.Advance(TimeSpan.FromMinutes(15)); Assert.True(limiter.TryAcquire());
    }

    [Fact] public void ReprobeForNonRetryableResponseIsCappedAndHonorsRelayBackoff()
    {
        Assert.Equal(TimeSpan.FromMinutes(15), NotificationService.ProbeDelay(new(false, [], "unauthorized", null, false), 1000));
        Assert.Equal(TimeSpan.FromMinutes(40), NotificationService.ProbeDelay(new(false, [], "unauthorized", TimeSpan.FromMinutes(40), false), 1000));
    }

    [Theory] [InlineData(-3600)] [InlineData(3600)]
    public void HeartbeatAckSampleRemainsValidAfterAWallClockCorrection(int delta)
    {
        var clock = new Clock(); long ack = clock.GetUtcNow().ToUnixTimeSeconds();
        var status = new RuntimeSnapshot { LastAckAt = ack, ProgressStamp = clock.GetTimestamp() }; clock.Jump(TimeSpan.FromSeconds(delta));
        using var json = JsonDocument.Parse(Heartbeat.Encode("fixture", status, clock, false));
        var sample = json.RootElement.GetProperty("lastAckAt");
        if (delta < 0) Assert.Equal(JsonValueKind.Null, sample.ValueKind);
        else Assert.Equal(ack, sample.GetInt64());
    }

    [Fact] public async Task DiagnosticsRedactArbitraryStringsCapAndSurviveFailures()
    {
        using var temp = new TempDirectory(); using var ring = new DiagnosticsRing(() => (temp.Path, Path.GetDirectoryName(temp.Path)!), TimeProvider.System);
        ring.Record("private-path-title-secret"); for (int i = 0; i < 5000; i++) ring.Record(i % 2 == 0 ? "restartRequired" : "stateRecovered");
        Assert.Equal(1024, ring.Read().Length); Assert.All(ring.Read(), e => Assert.Contains(e.Cause, CauseCodes.Allowed));
        string path = Path.Combine(temp.Path, "diagnostics", "diagnostics.ndjson"); await Until(() => File.Exists(path) && new FileInfo(path).Length > 0);
        // The writer rewrites asynchronously; Windows forbids reading while it holds the file.
        ring.Dispose(); await ring.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.InRange(new FileInfo(path).Length, 1, DiagnosticsRing.MaxBytes);
        Assert.DoesNotContain("private-path-title-secret", File.ReadAllText(path));
        using var failing = new DiagnosticsRing(() => throw new IOException("secret"), TimeProvider.System); failing.Record("stateUnavailable"); Assert.Single(failing.Read());
    }

    [Theory] [InlineData(2)] [InlineData(5)] [InlineData(32)] [InlineData(123)]
    public async Task SupervisorReopensEveryCompletedStateFailureWithHourlyRedactedLogs(int code)
    {
        using var temp = new TempDirectory(); int opens = 0; var clock = new Clock(); var logger = new RecordingLog { ThrowAfterRecording = code == 123 }; var pauses = new List<double>();
        using var harness = new ServiceHarness(temp.Path, clock, new PluginConfiguration(), logger: logger,
            factory: (path, root, token, owner) => ++opens <= 3 ? throw new IOException("private-path-secret", unchecked((int)0x80070000) | code) : new Journal(path, root, token, TimeSpan.FromSeconds(30), owner),
            retry: (delay, _) => { pauses.Add(delay.TotalSeconds); return Task.CompletedTask; });
        await harness.Service.StartAsync(default); await Until(() => harness.Service.Snapshot.StorageUnavailable == false && opens == 4);
        Assert.Equal(4, opens); Assert.Equal(new[] { 1d, 2d, 4d }, pauses); Assert.Single(logger.Messages); Assert.DoesNotContain("private-path-secret", logger.Messages[0]);
        Assert.False(harness.Service.ExecuteTask!.IsCompleted); Assert.DoesNotContain("Status", JsonSerializer.Serialize(harness.Config));
        await harness.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task AmbiguousOperationOrConstructorCleanupRequiresRestartUntilCleanThenAutomaticallyReopens(bool inCleanup)
    {
        using var temp = new TempDirectory(); using var release = new ManualResetEventSlim(); int opens = 0; var clock = new Clock(); StateIoWorker? blocked = null;
        using var harness = new ServiceHarness(temp.Path, clock, new PluginConfiguration(),
            factory: (path, root, token, owner) =>
            {
                if (Interlocked.Increment(ref opens) != 1) return new Journal(path, root, token, TimeSpan.FromSeconds(30), owner);
                blocked = new StateIoWorker(token, inCleanup ? TimeSpan.FromSeconds(3) : TimeSpan.FromMilliseconds(30), () => { if (inCleanup) release.Wait(); }); owner.Attach(blocked);
                if (!inCleanup) Assert.Throws<StatePersistenceException>(() => blocked.Invoke(() => release.Wait()));
                else blocked.Invoke(() => { });
                blocked.Dispose(); throw new StatePersistenceException(new IOException("secret"));
            }, retry: async (_, ct) => await Task.Delay(10, ct));
        await harness.Service.StartAsync(default); await Until(() => harness.Service.Snapshot.RestartRequired);
        Assert.Equal(1, opens); Assert.False(harness.Service.ExecuteTask!.IsCompleted); release.Set();
        await Until(() => opens == 2 && !harness.Service.Snapshot.StorageUnavailable); Assert.False(harness.Service.Snapshot.RestartRequired);
        await harness.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); blocked?.Dispose();
    }

    [Fact] public async Task FirstHeartbeatWaitsForSuccessfulOpen()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        using var blocked = new ManualResetEventSlim(); int opens = 0;
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" },
            factory: (path, root, token, owner) =>
            {
                Interlocked.Increment(ref opens); blocked.Wait(token);
                return new Journal(path, root, token, TimeSpan.FromSeconds(30), owner);
            });
        await h.Service.StartAsync(default);
        try
        {
            await Until(() => opens == 1);
            clock.Advance(TimeSpan.FromSeconds(12)); blocked.Set();
            await Pump(clock, () => h.Posts.Any(p => p.Route == "heartbeat"));
            using var beat = JsonDocument.Parse(h.Posts.First(p => p.Route == "heartbeat").Body);
            Assert.False(beat.RootElement.GetProperty("storageUnavailable").GetBoolean());
        }
        finally { blocked.Set(); await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    private sealed class UpdatingUser() : User("old", "auth", "reset")
    {
        internal Action? OnCheck;
        public override ICollection<Jellyfin.Database.Implementations.Entities.Permission> Permissions
        {
            get { Interlocked.Exchange(ref OnCheck, null)?.Invoke(); return base.Permissions; }
        }
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task AdminLossBeforeHangSurvivesAnOlderLookupAndTheWarningDelay(bool disabled)
    {
        using var temp = new TempDirectory(); var clock = new Clock(); using var release = new ManualResetEventSlim();
        var views = Directory.CreateDirectory(Path.Combine(temp.Path, "views"));
        var old = new UpdatingUser { Id = Guid.NewGuid() };
        var remaining = new User("remaining", "auth", "reset") { Id = Guid.NewGuid() };
        old.SetPermission(PermissionKind.IsAdministrator, true);
        remaining.SetPermission(PermissionKind.IsAdministrator, true);
        EventHandler<GenericEventArgs<User>>? updated = null;
        int hang = 0, entered = 0;
        var manager = Proxy<IUserManager>((method, args) =>
        {
            if (method.Name == "add_OnUserUpdated") { updated = (EventHandler<GenericEventArgs<User>>)args![0]!; return null; }
            if (method.Name == "remove_OnUserUpdated") return null;
            if (Volatile.Read(ref hang) != 0) { Interlocked.Increment(ref entered); release.Wait(); }
            return new User[] { old, remaining };
        });
        var adapter = new JellyfinCompat(Proxy<ILibraryManager>((_, _) => new List<MediaBrowser.Model.Entities.VirtualFolderInfo>()),
            manager, Proxy<IServerApplicationPaths>((_, _) => views.FullName));
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, adapter: adapter);
        await h.Service.StartAsync(default);
        try
        {
            int Beats() => h.Posts.Count(p => p.Route == "heartbeat");
            await Pump(clock, () => Beats() == 1 && h.Service.Snapshot.UncoveredStamp is null);
            Assert.Equal(2, h.Service.Snapshot.AdminUserHashes.Length);
            long verified = h.Service.Snapshot.AdminStamp;
            var changed = new User("changed", "auth", "reset") { Id = old.Id };
            changed.SetPermission(PermissionKind.IsAdministrator, disabled);
            changed.SetPermission(PermissionKind.IsDisabled, disabled);
            void LoseAccess()
            {
                updated!(manager, new(changed));
                Volatile.Write(ref hang, 1);
            }
            // Race a demotion after enumeration, while the old user's permissions are being read.
            if (disabled) LoseAccess();
            else
            {
                old.OnCheck = LoseAccess;
                clock.Advance(TimeSpan.FromMinutes(10));
                await Pump(clock, () => Beats() == 2);
            }
            await Pump(clock, () => Volatile.Read(ref entered) != 0);
            for (int i = 0; i < 4; i++)
            {
                int before = Beats();
                clock.Advance(TimeSpan.FromMinutes(11));
                await Pump(clock, () => Beats() > before);
                using var beat = JsonDocument.Parse(h.Posts.Last(p => p.Route == "heartbeat").Body);
                Assert.True(beat.RootElement.GetProperty("requiredCallStuck").GetBoolean());
            }
            // First heartbeat past the relay's 30-minute wait, 33 minutes after the first stuck report.
            using var warning = JsonDocument.Parse(h.Posts.Last(p => p.Route == "heartbeat").Body);
            Assert.Equal(Identity.UserHash(Identity.ServerKey("fixture"), remaining.Id),
                Assert.Single(warning.RootElement.GetProperty("adminUserHashes").EnumerateArray()).GetString());
            Assert.Equal(verified, h.Service.Snapshot.AdminStamp);
        }
        finally { release.Set(); await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task UserUpdateDuringAdminLookupKeepsVerifiedListWithoutError(bool previousTimeout)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        using var release = new ManualResetEventSlim();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] };
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        Delegate? updated = null;
        int queries = 0;
        var manager = Proxy<IUserManager>((method, args) =>
        {
            if (method.Name == "add_OnUserUpdated") { updated = (Delegate)args![0]!; return null; }
            if (method.Name == "remove_OnUserUpdated") return null;
            if (++queries == 1) updated!.DynamicInvoke(null, null);
            return Array.Empty<Jellyfin.Database.Implementations.Entities.User>();
        });
        var adapter = new JellyfinCompat(null!, manager, null!);
        adapter.StartRoster(clock);
        await h.Service.StartAsync(default);
        try
        {
            int Beats() => h.Posts.Count(p => p.Route == "heartbeat");
            await Pump(clock, () => Beats() == 1 && h.Service.CoveredLibraries.Contains(Id(8)));
            long verified = h.Service.Snapshot.AdminStamp;
            int pendingBeat = previousTimeout ? 3 : 2;
            if (previousTimeout)
            {
                // Finish the periodic roster check before blocking the administrator lookup.
                clock.Advance(TimeSpan.FromSeconds(580) - clock.GetElapsedTime(verified));
                await Pump(clock, () => h.Service.Snapshot.ProgressStamp == clock.GetTimestamp());
                fake.Block = release; fake.BlockOp = "admins";
                clock.Advance(TimeSpan.FromSeconds(20));
                await Pump(clock, () => fake.Entered != 0);
                clock.Advance(TimeSpan.FromSeconds(16));
                await Pump(clock, () => Beats() == 2 && h.Service.CoveredLibraries.IsEmpty);
                release.Set();
                await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)) && h.Service.Snapshot.ErrorCode == "requiredCallTimeout");
                Assert.Equal("not", h.Service.Health().Health);
            }
            fake.AdminLookup = adapter.AdminUserHashes;
            clock.Advance(TimeSpan.FromMinutes(10));
            await Pump(clock, () => Beats() == pendingBeat && h.Service.Snapshot.ProgressStamp == clock.GetTimestamp());
            using var beat = JsonDocument.Parse(h.Posts.Last(p => p.Route == "heartbeat").Body);
            Assert.Equal(1, queries);
            Assert.Equal(verified, h.Service.Snapshot.AdminStamp);
            Assert.Equal(UserHash, Assert.Single(beat.RootElement.GetProperty("adminUserHashes").EnumerateArray()).GetString());
            Assert.Equal("none", beat.RootElement.GetProperty("errorCode").GetString());
            Assert.False(beat.RootElement.GetProperty("requiredCallStuck").GetBoolean());
            Assert.Equal("none", h.Service.Snapshot.ErrorCode);
            Assert.Equal("healthy", h.Service.Health().Health);

            clock.Advance(TimeSpan.FromMinutes(10));
            await Pump(clock, () => Beats() == pendingBeat + 1);
            Assert.Equal(2, queries);
            Assert.Empty(h.Service.Snapshot.AdminUserHashes);
        }
        finally { release.Set(); await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); adapter.StopRoster(); }
    }

    [Fact] public async Task LiveLaneRecoversAfterThirtyMinuteStallWithoutRestart()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); using var release = new ManualResetEventSlim();
        Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            int Beats() => h.Posts.Count(p => p.Route == "heartbeat");
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)) && Beats() == 1, 0.1);
            string boot = h.Service.Snapshot.BootId;
            // Refresh the roster before the heartbeat so no second lookup times out behind it.
            clock.Advance(TimeSpan.FromSeconds(580) - clock.GetElapsedTime(h.Service.Snapshot.AdminStamp));
            await Pump(clock, () => h.Service.Snapshot.ProgressStamp == clock.GetTimestamp());
            fake.Block = release; fake.BlockOp = "admins";
            clock.Advance(TimeSpan.FromSeconds(20));
            await Pump(clock, () => fake.Entered != 0);
            clock.Advance(TimeSpan.FromSeconds(16));
            await Pump(clock, () => Beats() == 2);
            clock.Advance(TimeSpan.FromMinutes(31));
            await Pump(clock, () => h.Service.Snapshot.ErrorCode == "jellyfinStalled" && Beats() == 3);
            Assert.Equal("not", h.Service.Health().Health);

            release.Set();
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            fake.Add(2); h.EmitAdd(2);
            await Pump(clock, () => h.Service.Snapshot.LastAckAt != null);
            Assert.Equal(Id(2), Assert.Single(SentEvents(h)).GetProperty("id").GetString());
            clock.Advance(TimeSpan.FromMinutes(5));
            await Pump(clock, () => Beats() == 4 && h.Service.Snapshot.ProgressStamp == clock.GetTimestamp());
            using var beat = JsonDocument.Parse(h.Posts.Last(p => p.Route == "heartbeat").Body);
            Assert.Equal(boot, beat.RootElement.GetProperty("bootId").GetString());
            Assert.Equal("none", beat.RootElement.GetProperty("errorCode").GetString());
            Assert.False(beat.RootElement.GetProperty("requiredCallStuck").GetBoolean());
            Assert.Equal("healthy", h.Service.Health().Health);
        }
        finally { release.Set(); await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task StuckLiveLaneRetainsAdminsThroughWarningButNotBeyondOneHour()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); using var release = new ManualResetEventSlim();
        Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)) && h.Posts.Any(p => p.Route == "heartbeat"));
            long verified = h.Service.Snapshot.AdminStamp;
            fake.Block = release; fake.BlockedId = Id(1); fake.BlockOp = "get"; h.EmitUpdate(1);
            await Pump(clock, () => fake.Entered != 0);
            for (int i = 1; i <= 6; i++)
            {
                int seen = h.Posts.Count(p => p.Route == "heartbeat");
                clock.Advance(TimeSpan.FromMinutes(11));
                await Pump(clock, () => h.Posts.Count(p => p.Route == "heartbeat") > seen);
                using var beat = JsonDocument.Parse(h.Posts.Last(p => p.Route == "heartbeat").Body);
                Assert.True(beat.RootElement.GetProperty("requiredCallStuck").GetBoolean());
                var hashes = beat.RootElement.GetProperty("adminUserHashes").EnumerateArray();
                // The fourth heartbeat is 33 minutes after the first unhealthy one.
                if (i <= 5) Assert.Equal(UserHash, Assert.Single(hashes).GetString()); else Assert.Empty(hashes);
                Assert.Equal(verified, h.Service.Snapshot.AdminStamp);
            }
        }
        finally { release.Set(); await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task IdleHeartbeatFailuresWithdrawLocalHealthAndRecover(bool rejected)
    {
        using var temp = new TempDirectory(); var clock = new Clock(); bool repaired = false;
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" },
            send: (request, _) => repaired ? Task.FromResult(ApprovalResponse(request)) :
                rejected ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)) : throw new HttpRequestException());
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Posts.Count >= 1 && h.Service.Snapshot.SetupHash.Length != 0);
            Assert.Equal("healthy", h.Service.Health().Health);
            clock.Advance(TimeSpan.FromMinutes(10));
            await Pump(clock, () => h.Posts.Count >= 2 && h.Service.Snapshot.ProgressStamp == clock.GetTimestamp());
            if (!rejected)
            {
                Assert.Equal("healthy", h.Service.Health().Health);
                clock.Advance(TimeSpan.FromMinutes(5));
                await Pump(clock, () => h.Service.Snapshot.ProgressStamp == clock.GetTimestamp());
            }
            Assert.Equal("not", h.Service.Health().Health);
            Assert.Equal(rejected ? "unauthorized" : "relayUnreachable", h.Service.Snapshot.ErrorCode);
            repaired = true;
            clock.Advance(TimeSpan.FromMinutes(10));
            await Pump(clock, () => h.Posts.Count >= 3 && h.Service.Health().Health == "healthy");
            Assert.Equal("none", h.Service.Snapshot.ErrorCode);
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Theory] [InlineData(1)] [InlineData(2)]
    public async Task NetworkFailurePreservesOnlyConfirmedCredentialRejections(int rejections)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        bool repaired = false;
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" },
            send: (request, _) => repaired ? Task.FromResult(ApprovalResponse(request)) :
                request.RequestUri!.Segments[^1] == "heartbeat" ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)) :
                throw new HttpRequestException());
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.Snapshot.ErrorCode == "unauthorized");
            if (rejections == 2)
            {
                clock.Advance(TimeSpan.FromMinutes(10));
                await Pump(clock, () => h.Service.Snapshot.RelayFailed && h.Service.Snapshot.ProgressStamp == clock.GetTimestamp());
            }
            var bind = h.Service.Bind(Id(100), "profile", UserHash, default);
            await Pump(clock, () => bind.IsCompleted);
            Assert.False(await bind);
            Assert.Equal("bindings", h.Posts.Last().Route);
            Assert.Equal(rejections == 2 ? "not" : "healthy", h.Service.Health().Health);

            repaired = true;
            clock.Advance(TimeSpan.FromSeconds(3));
            var retry = h.Service.Bind(Id(100), "profile", UserHash, default);
            await Pump(clock, () => retry.IsCompleted);
            Assert.True(await retry);
            Assert.Equal("healthy", h.Service.Health().Health);
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task SingleMissedHeartbeatKeepsHealthUntilAnotherExchangeFails()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        int attempts = 0;
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" },
            send: (request, _) => ++attempts is 1 or 4 ? Task.FromResult(ApprovalResponse(request)) : throw new HttpRequestException());
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Posts.Count == 1 && h.Service.Health().Health == "healthy");
            async Task MissOneHeartbeat()
            {
                int before = h.Posts.Count;
                clock.Advance(TimeSpan.FromMinutes(10));
                await Pump(clock, () => h.Service.Snapshot.ErrorCode == "relayUnreachable");
                clock.Advance(TimeSpan.FromMinutes(4));
                await Pump(clock, () => h.Service.Snapshot.ProgressStamp == clock.GetTimestamp());
                Assert.Equal(before + 1, h.Posts.Count);
                Assert.Equal("healthy", h.Service.Health().Health);
            }
            await MissOneHeartbeat();
            clock.Advance(TimeSpan.FromMinutes(5));
            await Pump(clock, () => h.Service.Snapshot.RelayFailed);
            Assert.Equal("not", h.Service.Health().Health);
            clock.Advance(TimeSpan.FromMinutes(10));
            await Pump(clock, () => h.Service.Snapshot.ErrorCode == "none" && h.Service.Health().Health == "healthy");
            await MissOneHeartbeat();
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task SuccessfulEventRetryClearsOnlyInvalidConfiguration(bool inventoryFails)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds(), outbox: true);
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)], Failure = "duplicate" }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.Snapshot.ErrorCode == "invalidConfiguration");
            Assert.Empty(SentEvents(h));
            fake.Failure = null;
            clock.Advance(TimeSpan.FromMinutes(10));
            await Pump(clock, () => h.Posts.Count(p => p.Route == "heartbeat") >= 2);
            Assert.Equal("invalidConfiguration", h.Service.Snapshot.ErrorCode);
            if (inventoryFails)
            {
                fake.FailInventory = true;
                clock.Advance(TimeSpan.FromMinutes(2));
                await Pump(clock, () => h.Service.Snapshot.ErrorCode == "inventoryIncomplete");
            }
            clock.Advance(TimeSpan.FromMinutes(inventoryFails ? 3 : 5));
            await Pump(clock, () => SentEvents(h).Any() && h.Service.Snapshot.OutboxDepth == 0);
            Assert.Equal(inventoryFails ? "inventoryIncomplete" : "none", h.Service.Snapshot.ErrorCode);
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task InvalidRelayOriginImmediatelyWithdrawsIdleHealth()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture", RelayOrigin = "" });
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.Snapshot.SetupHash.Length != 0 && !h.Service.Snapshot.StorageUnavailable);
            Assert.Equal("not", h.Service.Health().Health);
            Assert.Equal("invalidConfiguration", h.Service.Snapshot.ErrorCode);
            Assert.Empty(h.Posts);
            h.Config.RelayOrigin = RelayClient.Origin;
            await Pump(clock, () => h.Service.Health().Health == "healthy" && h.Service.Snapshot.ErrorCode == "none");
            h.Config.RelayOrigin += "/";
            Assert.Equal("not", h.Service.Health().Health);
            Assert.Equal("invalidConfiguration", h.Service.Snapshot.ErrorCode);
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task SuccessfulHeartbeatCannotClearBindingFailure()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds(), binding: true);
        bool repaired = false;
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake,
            send: (request, _) => Task.FromResult(!repaired && request.RequestUri!.Segments[^1] == "bindings"
                ? new HttpResponseMessage(HttpStatusCode.Forbidden) : ApprovalResponse(request)));
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Posts.Any(p => p.Route == "bindings") && h.Service.CoveredLibraries.Contains(Id(8)));
            clock.Advance(TimeSpan.FromMinutes(11));
            await Pump(clock, () => h.Posts.Count(p => p.Route == "heartbeat") >= 2 && h.Service.Snapshot.ProgressStamp == clock.GetTimestamp());
            Assert.Equal("unauthorized", h.Service.Snapshot.ErrorCode);
            Assert.Equal("healthy", h.Service.Health().Health);
            repaired = true;
            clock.Advance(TimeSpan.FromMinutes(5));
            await Pump(clock, () => h.Posts.Count(p => p.Route == "bindings") == 2 && h.Service.Snapshot.ErrorCode == "none");
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task FailedRemovalChecksCountTitlesAndRetireIndividually()
    {
        using var temp = new TempDirectory(); using var journal = new Journal(temp.Path);
        var clock = new Clock(); var fake = new CompatFake { Failure = "folders" };
        using var lanes = new LibraryLanes(fake, "key", clock);
        var engine = new Engine(journal, lanes, "key", clock);
        async Task Fail(int number, int folder)
        {
            var removal = Event(number) with { Op = "rm", Folders = [Id(folder)], FirstSeenAt = 100 };
            engine.Put(removal);
            await Assert.ThrowsAsync<IOException>(() => engine.Submit(lanes, removal, 1500));
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        await Fail(1, 8);
        await Fail(2, 8);
        Assert.Equal(0L, engine.EvaluationFailure);
        await Fail(3, 9);
        Assert.Equal(0L, engine.EvaluationFailure);
        engine.Drop(Id(1));
        Assert.Equal(clock.TimestampFrequency, engine.EvaluationFailure);
        engine.Drop(Id(2));
        Assert.Null(engine.EvaluationFailure);
    }

    [Fact] public async Task RestoredAdditionAndQuietRepairCountAsOneFailingTitle()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)], Failure = "audience" }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            long received = clock.GetUtcNow().ToUnixTimeSeconds();
            fake.Add(2); h.EmitAdd(2);
            await Pump(clock, () => h.Service.Snapshot.ErrorCode == "itemEvaluationFailed");
            h.EmitRemove(fake.Items[Id(2)]); h.EmitAdd(2);
            await AdvanceTo(clock, h, clock.GetTimestamp(), 660);
            Assert.True(fake.LookupFailures > 2);
            Assert.Null(h.Service.Snapshot.RequiredFailureStamp);
            Assert.Equal("healthy", h.Service.Health().Health);

            fake.Failure = null;
            await Pump(clock, () => SentEvents(h).Count() >= 2);
            AssertOriginalAndRepair(SentEvents(h), received, null);
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task OneDamagedTitleNeverReportsAStuckCallOverADay()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)], Failure = "audience" }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            long start = clock.GetTimestamp();
            fake.Add(2); h.EmitAdd(2);
            await AdvanceTo(clock, h, start, 660);
            Assert.True(fake.LookupFailures > 1);
            Assert.Equal("healthy", h.Service.Health().Health);
            await AdvanceTo(clock, h, start, 1250);
            Assert.Equal("not", h.Service.Health().Health);
            Assert.NotNull(h.Service.Snapshot.OldestAdditionStamp);
            await AdvanceTo(clock, h, start, 1850);
            Assert.Equal("healthy", h.Service.Health().Health);
            for (int hour = 1; hour <= 24; hour++)
            {
                clock.Advance(TimeSpan.FromSeconds(hour * 3600 - clock.GetElapsedTime(start).TotalSeconds));
                await Pump(clock, () => h.Service.Snapshot.ProgressStamp == clock.GetTimestamp());
                Assert.Null(h.Service.Snapshot.RequiredFailureStamp);
            }
            Assert.All(h.Posts.Where(p => p.Route == "heartbeat"), post =>
            {
                using var beat = JsonDocument.Parse(post.Body);
                Assert.False(beat.RootElement.GetProperty("requiredCallStuck").GetBoolean());
            });
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Theory]
    [InlineData("audience", false)]
    [InlineData("audience", true)]
    [InlineData("metadata", true)]
    [InlineData("roster", true)]
    public async Task FailedLookupsCountDespiteCachedAudienceOrProviderCancellation(string failure, bool cancelled)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)], AudienceAllowed = false }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            if (failure == "audience")
            {
                fake.Add(3); h.EmitAdd(3);
                await Pump(clock, () => fake.AudienceCalls == 1 && h.Service.Snapshot.OldestAdditionStamp == null);
            }
            await AdvanceTo(clock, h, clock.GetTimestamp(), 30);
            fake.CancelLookup = cancelled;
            fake.Failure = failure;
            long start = clock.GetTimestamp();
            fake.Add(2); h.EmitAdd(2);
            fake.Add(6); h.EmitAdd(6);
            await AdvanceTo(clock, h, start, 690);
            Assert.True(fake.LookupFailures >= 2);
            Assert.Equal("not", h.Service.Health().Health);
            Assert.True(Heartbeat.Age(clock, h.Service.Snapshot.RequiredFailureStamp) >= 600);
            Assert.Equal(failure == "roster" ? "adapterUnavailable" : "itemEvaluationFailed", h.Service.Snapshot.ErrorCode);
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Theory] [InlineData("metadata")] [InlineData("audience")]
    public async Task RequiredWorkFailureSurvivesOnlyUntilTheSameKindSucceeds(string failure)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds(), binding: true);
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)) && h.Posts.Any(p => p.Route == "heartbeat"));
            // A removal needs only an audience. The broken audience case still reads metadata.
            if (failure == "metadata")
            {
                Assert.True(fake.Items.TryRemove(Id(1), out var removed));
                h.EmitRemove(removed);
            }
            fake.Failure = failure;
            long start = clock.GetTimestamp();
            fake.Add(2); h.EmitAdd(2);
            fake.Add(6); h.EmitAdd(6);
            await Pump(clock, () => h.Service.Snapshot.RequiredFailureStamp != null);
            long? since = h.Service.Snapshot.RequiredFailureStamp;
            Assert.NotNull(since);
            await AdvanceTo(clock, h, start, 660);
            if (failure == "metadata")
                await Pump(clock, () => SentEvents(h).Any(e => e.GetProperty("op").GetString() == "rm"));
            else Assert.True(fake.Reads.Count(id => id == Id(2)) > 1);
            Assert.Equal(since, h.Service.Snapshot.RequiredFailureStamp);
            Assert.Equal("not", h.Service.Health().Health);

            async Task DeliverAnotherTitle(int id)
            {
                fake.Add(id); h.EmitAdd(id);
                await Pump(clock, () => SentEvents(h).Any(e => e.GetProperty("id").GetString() == Id(id)));
                Assert.True(h.Service.Snapshot.RequiredFailureStamp is not long stamp || stamp > since);
            }
            await DeliverAnotherTitle(3);
            Assert.Equal("healthy", h.Service.Health().Health);
            // The broken title still matters locally after the grace period, only while audible.
            if (failure == "metadata") fake.CensusIds = [fake.Items[Id(3)].Id];
            await AdvanceTo(clock, h, start, 1100);
            await DeliverAnotherTitle(4);
            Assert.Equal("healthy", h.Service.Health().Health);
            await AdvanceTo(clock, h, start, 1230);
            Assert.Equal("not", h.Service.Health().Health);
            Assert.NotNull(h.Service.Snapshot.OldestAdditionStamp);
            using var beat = JsonDocument.Parse(h.Posts.Last(p => p.Route == "heartbeat").Body);
            Assert.False(beat.RootElement.GetProperty("requiredCallStuck").GetBoolean());
            await AdvanceTo(clock, h, start, 1500);
            await DeliverAnotherTitle(5);
            await AdvanceTo(clock, h, start, 1810);
            Assert.Null(h.Service.Snapshot.OldestAdditionStamp);
            Assert.Equal("healthy", h.Service.Health().Health);
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Theory] [InlineData("roster")] [InlineData("audience")]
    public async Task RequiredWorkFailureWaitsTenMinutesAndRecoversAtTwelve(string failure)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds(), binding: true);
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)) && h.Posts.Any(p => p.Route == "heartbeat"), 0.1);
            // Start shortly before a heartbeat so the following one samples a sustained outage.
            await AdvanceTo(clock, h, clock.GetTimestamp(), 540);
            fake.Failure = failure;
            await AdvanceTo(clock, h, clock.GetTimestamp(), 25);
            fake.Add(2); h.EmitAdd(2);
            if (failure == "audience") { fake.Add(6); h.EmitAdd(6); }
            string cause = failure == "roster" ? "adapterUnavailable" : "itemEvaluationFailed";
            await Pump(clock, () => h.Service.Snapshot.RequiredFailureStamp != null && h.Service.Snapshot.ErrorCode == cause, 0.1);
            long since = h.Service.Snapshot.RequiredFailureStamp!.Value;
            await AdvanceTo(clock, h, since, 590);
            Assert.Equal("healthy", h.Service.Health().Health);
            clock.Advance(TimeSpan.FromSeconds(600) - clock.GetElapsedTime(since));
            Assert.Equal("not", h.Service.Health().Health);
            await AdvanceTo(clock, h, since, 720);
            using var beat = JsonDocument.Parse(h.Posts.Last(p => p.Route == "heartbeat").Body);
            Assert.True(beat.RootElement.GetProperty("requiredCallStuck").GetBoolean());
            Assert.Equal(cause, beat.RootElement.GetProperty("errorCode").GetString());
            fake.Failure = null;
            await Pump(clock, () => h.Service.Health().Health == "healthy" && h.Service.Snapshot.ErrorCode == "none" && SentEvents(h).Any());
            string[] expected = failure == "audience" ? [Id(2), Id(6)] : [Id(2)];
            await Pump(clock, () => SentEvents(h).Count() >= expected.Length);
            Assert.Equal(expected, SentEvents(h).Select(e => e.GetProperty("id").GetString()).Order());
            Assert.All(SentEvents(h), alert =>
            {
                Assert.Equal("live", alert.GetProperty("origin").GetString());
                Assert.False(alert.TryGetProperty("quiet", out _));
            });
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    private static async Task AdvanceTo(Clock clock, ServiceHarness h, long start, int seconds)
    {
        TimeSpan step = TimeSpan.FromSeconds(5), left;
        while ((left = TimeSpan.FromSeconds(seconds) - clock.GetElapsedTime(start)) > TimeSpan.Zero)
        {
            clock.Advance(left < step ? left : step);
            await Task.Delay(5);
        }
        await Pump(clock, () => h.Service.Snapshot.ProgressStamp == clock.GetTimestamp());
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task ScanHoldAndEvaluatedEmptyAudienceStayHealthyPastTwentyMinutes(bool scan)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0) with { BaselineComplete = false }], Digest = scan ? "aaaaaaaaaaaaaaaa" : null,
            ReadyValue = scan, AudienceAllowed = scan };
        fake.Add(1);
        bool running = false;
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" },
            compat: fake, tasks: RefreshTasks(() => running, last: () => FinishedScan(clock)));
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            running = scan;
            long start = clock.GetTimestamp();
            fake.Add(2); h.EmitAdd(2);
            await Pump(clock, () => fake.Reads.Contains(Id(2)));
            await AdvanceTo(clock, h, start, 1260);
            Assert.Equal(scan, fake.AudienceCalls == 0);
            Assert.Empty(SentEvents(h));
            Assert.Equal("healthy", h.Service.Health().Health);
            if (scan)
            {
                running = false;
                await Pump(clock, () => SentEvents(h).Any());
                Assert.Single(SentEvents(h));
            }
            else
            {
                // An update invalidates the empty result. A failed retry must count again.
                fake.Failure = "audience"; h.EmitUpdate(2);
                await Pump(clock, () => h.Service.Snapshot.ErrorCode == "itemEvaluationFailed");
                Assert.Equal("not", h.Service.Health().Health);
                fake.Failure = null;
                await Pump(clock, () => h.Service.Health().Health == "healthy");
                await AdvanceTo(clock, h, start, 1850);
                await Pump(clock, () => h.Service.Snapshot.DroppedTotal == 1);
                Assert.Empty(SentEvents(h));
            }
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task ProgressingBaselineAndCoveredRefreshStayHealthy(bool firstInstall)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake { Libraries = [FixtureLibrary(0) with { BaselineComplete = false }] };
        const int titles = 34_000;
        for (int i = 1; i <= titles; i++) fake.Add(i);
        if (!firstInstall)
        {
            using var journal = new Journal(temp.Path);
            journal.Commit(new Change { Kind = "library", Library = FixtureLibrary(0) });
            foreach (var id in fake.Items.Keys)
                journal.State.Apply(new() { Kind = "title", Title = new(id, "Movie", [Id(8)], null, 1, 0) });
            journal.Compact();
        }
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            if (!firstInstall)
            {
                await h.StepUntil(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
                // Covered passes only need reads for differences. Confirm
                // transfers to another folder without individual removals.
                fake.CensusIds = [];
                fake.DescribeFolders = [Id(9)];
                await h.Step(clock, TimeSpan.FromMinutes(16));
            }
            // Keep every read below its deadline while a single pass spans more
            // than two heartbeat intervals and the entire coverage grace period.
            await h.StepUntil(clock, () => fake.Reads.Count > 0);
            for (int i = 0; i < 250; i++)
            {
                int before = fake.Reads.Count;
                await h.Step(clock, TimeSpan.FromSeconds(8));
                await h.StepUntil(clock, () => fake.Reads.Count > before);
            }
            Assert.InRange(fake.Reads.Count, 251, titles - 1);
            Assert.Equal(!firstInstall, h.Service.CoveredLibraries.Contains(Id(8)));
            Assert.Equal("healthy", h.Service.Health().Health);
            if (!firstInstall) Assert.Null(h.Service.Snapshot.UncoveredStamp);
            using var beat = JsonDocument.Parse(h.Posts.Last(p => p.Route == "heartbeat").Body);
            Assert.InRange(beat.RootElement.GetProperty("uncoveredAge").GetInt64(), 0, firstInstall ? 30 : 0);
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task AnotherBaselineCannotHideAFailedLibrary(bool remove)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var a = FixtureLibrary(0) with { BaselineComplete = false };
        var b = a with { DirectoryKey = Identity.Hash("second"), Id = Id(9) };
        var fake = new CompatFake { Libraries = [a, b], DescribeFolders = [b.Id], FailingLibrary = a.Id };
        for (int i = 1; i <= 50_000; i++) fake.Add(i);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await h.StepUntil(clock, () => h.Service.Snapshot.ErrorCode == "reconcileFailed" && fake.Reads.Count > 0);
            // B advances for over an hour, with every live call inside its 15-second deadline.
            string? afterThirtyMinutes = null;
            for (int i = 1; i <= 460; i++)
            {
                int before = fake.Reads.Count;
                await h.Step(clock, TimeSpan.FromSeconds(8));
                await h.StepUntil(clock, () => fake.Reads.Count > before);
                if (i == 230) afterThirtyMinutes = h.Service.Health().Health;
            }
            Assert.Equal("not", afterThirtyMinutes);
            Assert.Equal(2, h.Service.Snapshot.BaselineLibrariesRemaining);
            Assert.Equal("not", h.Service.Health().Health);
            using var beat = JsonDocument.Parse(h.Posts.Last(p => p.Route == "heartbeat").Body);
            Assert.True(beat.RootElement.GetProperty("uncoveredAge").GetInt64() > 1800);
            Assert.False(beat.RootElement.GetProperty("requiredCallStuck").GetBoolean());

            if (remove) fake.Libraries = [b];
            else { fake.CensusIds = [Guid.ParseExact(Id(1), "N")]; fake.FailingLibrary = null; }
            await h.StepUntil(clock, () => h.Service.Health().Health == "healthy");
            if (remove) Assert.Equal(1, h.Service.Snapshot.BaselineLibrariesRemaining);
            else Assert.Contains(a.Id, h.Service.CoveredLibraries);
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task RepeatingTheSameBaselinePrefixCannotHideAStall()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var fake = new CompatFake
        {
            Libraries = [FixtureLibrary(0) with { BaselineComplete = false }], Failure = "metadata",
            CensusIds = [Guid.ParseExact(Id(1), "N"), Guid.ParseExact(Id(2), "N")]
        };
        fake.Add(1); fake.Add(2);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.Snapshot.ErrorCode == "reconcileFailed");
            clock.Advance(TimeSpan.FromMinutes(31));
            await Pump(clock, () => fake.Reads.Count >= 2 && h.Service.Snapshot.ProgressStamp == clock.GetTimestamp());
            Assert.Equal("not", h.Service.Health().Health);
            Assert.True(Heartbeat.Age(clock, h.Service.Snapshot.UncoveredStamp) > 1800);
            fake.Failure = null;
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)) && h.Service.Health().Health == "healthy");
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task IndependentHeartbeatKeepsLeaseAndLastKnownCountersWhileWorkerCannotProgress()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); using var blocked = new ManualResetEventSlim(); int opens = 0;
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, factory: (path, root, token, owner) =>
        { Interlocked.Increment(ref opens); blocked.Wait(); return new Journal(path, root, token, TimeSpan.FromSeconds(30), owner); });
        await h.Service.StartAsync(default); await Until(() => opens == 1);
        clock.Advance(TimeSpan.FromSeconds(29)); await Task.Delay(25); Assert.Empty(h.Posts);
        clock.Advance(TimeSpan.FromSeconds(1)); await Until(() => h.Posts.Count != 0);
        for (int i = 0; i < 4; i++) { clock.Advance(TimeSpan.FromMinutes(10)); await Pump(clock, () => h.Posts.Count >= i + 2); }
        var posts = h.Posts.ToArray(); Assert.All(posts, p => { using var j = JsonDocument.Parse(p.Body); Assert.Equal(3, j.RootElement.GetProperty("v").GetInt32()); Assert.Equal(1200, j.RootElement.GetProperty("leaseSeconds").GetInt32()); Assert.Equal(typeof(Plugin).Assembly.GetName().Version!.ToString(), j.RootElement.GetProperty("version").GetString()); });
        using var last = JsonDocument.Parse(posts[^1].Body); Assert.True(last.RootElement.GetProperty("progressAge").GetInt64() > 300);
        blocked.Set(); await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact] public async Task BindUsesOnlySessionUserRetainsAcrossRestartAndHealthHasExactShape()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); var config = new PluginConfiguration { Enabled = true, Secret = "fixture" };
        using (var h = new ServiceHarness(temp.Path, clock, config))
        {
            await h.Service.StartAsync(default); await Pump(clock, () => h.Service.Snapshot.StateBytes > 0);
            var controller = Controller(h.Service, Guid.ParseExact(Id(1), "N"));
            var request = JsonSerializer.Deserialize<BindRequest>("{\"registration\":\"" + Id(100) + "\",\"profile\":\"profile\",\"UserId\":\"" + Id(2) + "\",\"UserHash\":\"attacker\"}")!;
            var binding = controller.Bind(request, default); await Pump(clock, () => binding.IsCompleted && h.Service.Snapshot.Bindings.Length != 0 && h.Posts.Any(p => p.Route == "bindings")); Assert.IsType<OkResult>(await binding);
            var stored = Assert.Single(h.Service.Snapshot.Bindings); Assert.Equal(Identity.UserHash(Identity.ServerKey("fixture"), Guid.ParseExact(Id(1), "N")), stored.UserHash);
            var response = controller.Health().Value!; using var json = JsonDocument.Parse(JsonSerializer.Serialize(response)); Assert.Equal(new[] { "health", "setupId" }, json.RootElement.EnumerateObject().Select(p => p.Name));
            Assert.Equal(Identity.Hash("fixture"), response.SetupId);
            int reports = h.Posts.Count(p => p.Route == "bindings");
            var rebind = controller.Bind(request, default); await Pump(clock, () => rebind.IsCompleted && h.Posts.Count(p => p.Route == "bindings") > reports); Assert.IsType<OkResult>(await rebind);
            await Pump(clock, () => h.Service.Health().Health == "healthy"); config.Secret = "rotated";
            Assert.Equal("not", h.Service.Health().Health); Assert.Equal(Identity.Hash("rotated"), h.Service.Health().SetupId);
            await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30));
        }
        using var reopened = OpenAfterStop(temp.Path); Assert.Single(reopened.State.Bindings);
    }

    [Fact] public async Task EndpointsRequireSignedInSessionAndDiagnosticsRequiresElevation()
    {
        using var temp = new TempDirectory(); using var h = new ServiceHarness(temp.Path, new Clock(), new PluginConfiguration());
        var controller = Controller(h.Service, null);
        Assert.IsType<UnauthorizedResult>(await controller.Bind(new(Id(1), "profile"), default)); Assert.IsType<UnauthorizedResult>(controller.Health().Result);
        var type = typeof(NotificationsController); Assert.NotNull(type.GetCustomAttribute<AuthorizeAttribute>());
        Assert.Equal("RequiresElevation", type.GetMethod(nameof(NotificationsController.Diagnostics))!.GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        Assert.Null(type.GetMethod(nameof(NotificationsController.Health))!.GetCustomAttribute<AuthorizeAttribute>());
    }

    private static Library FixtureLibrary(long until) => new(Identity.Hash("library"), Id(8), [], true, true, until);
    private static void Seed(string path, long now, bool binding = false, bool outbox = false)
    {
        using (var j = new Journal(path))
        {
            j.Commit(new Change { Kind = "library", Library = FixtureLibrary(now - 8 * 86400) }, new() { Kind = "title", Title = new(Id(1), "Movie", [Id(8)], null, 1, 0) });
            if (binding) j.Commit(new Change { Kind = "binding", Binding = new(Id(999), "profile", UserHash, Identity.Hash("fixture")) });
        }
        if (outbox)
        {
            using var current = new Journal(path, Path.GetDirectoryName(path)!, default, TimeSpan.FromSeconds(30), versioned: true);
            current.Commit(new Change { Kind = "notice", Notice = Event(100) with { Id = Id(1), QueuedAt = now, FirstSeenAt = now, At = now, SetupHash = Identity.Hash("fixture"), Audience = [UserHash] } });
        }
    }
    private static IEnumerable<JsonElement> SentEvents(ServiceHarness h)
    {
        foreach (var post in h.Posts.Where(p => p.Route == "events"))
        { using var json = JsonDocument.Parse(post.Body); foreach (var e in json.RootElement.GetProperty("events").EnumerateArray()) yield return e.Clone(); }
    }

    [Fact] public async Task SingleReadyAdditionPostsWithinTwoSeconds()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        var eventTimes = new ConcurrentQueue<long>();
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake,
            send: (request, _) => { if (request.RequestUri!.Segments[^1] == "events") eventTimes.Enqueue(clock.GetTimestamp()); return Task.FromResult(ApprovalResponse(request)); });
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            fake.Add(2); h.EmitAdd(2);
            await Pump(clock, () => h.Service.Snapshot.OutboxDepth == 1);
            long ready = clock.GetTimestamp();
            await AdvanceClock(clock, TimeSpan.FromSeconds(2));
            Assert.Equal(Id(2), Assert.Single(SentEvents(h)).GetProperty("id").GetString());
            Assert.InRange(clock.GetElapsedTime(ready, Assert.Single(eventTimes)), TimeSpan.Zero, TimeSpan.FromSeconds(2));
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task FiftyAdditionsOverThreeMinutesPostThroughoutTheBurstWithinTheSharedLimiter()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds(), binding: true);
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        var attempts = new ConcurrentQueue<(string Route, long At)>();
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake,
            send: (request, _) => { attempts.Enqueue((request.RequestUri!.Segments[^1], clock.GetTimestamp())); return Task.FromResult(ApprovalResponse(request)); });
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            for (int i = 0; i < 50; i++)
            {
                fake.Add(i + 2); h.EmitAdd(i + 2);
                // Forty early arrivals saturate the limiter; the tail continues through t=180 s.
                // No interval leaves the old sender's 60 s quiet period.
                if (i < 49) await AdvanceClock(clock, TimeSpan.FromSeconds(i < 39 ? 1.25 : 13.125));
            }
            await AdvanceClock(clock, TimeSpan.FromSeconds(5));
            Assert.Equal(50, SentEvents(h).Count());
            Assert.True(attempts.Count(p => p.Route == "events") >= 15);
            var limited = attempts.Where(p => p.Route is "events" or "bindings").Select(p => p.At).ToArray();
            Assert.All(limited, at => Assert.InRange(limited.Count(t => t > at - TimeSpan.FromMinutes(1).Ticks && t <= at), 1, 20));
            var events = attempts.Where(p => p.Route == "events").Select(p => p.At).ToArray();
            Assert.All(events, at => Assert.InRange(events.Count(t => t > at - TimeSpan.FromMinutes(1).Ticks && t <= at), 1, 10));
            Assert.All(h.Posts.Where(p => p.Route == "events"), p =>
            {
                Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(p.Body), 1, 48 * 1024);
                using var json = JsonDocument.Parse(p.Body); Assert.InRange(json.RootElement.GetProperty("events").GetArrayLength(), 1, 50);
            });
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task SimultaneousReadyResultsShareOnePostWithoutWaitingForLaterUnreadySignals()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            for (int i = 2; i <= 11; i++) { fake.Add(i); h.EmitAdd(i); }
            // Wait in small fake-clock steps so asynchronous library lanes settle within the batch window.
            for (int i = 0; i < 80 && h.Service.Snapshot.OutboxDepth < 10; i++) await AdvanceClock(clock, TimeSpan.FromMilliseconds(25));
            Assert.Equal(10, h.Service.Snapshot.OutboxDepth);
            fake.ReadyValue = false;
            for (int i = 12; i < 16; i++) { fake.Add(i); h.EmitAdd(i); await AdvanceClock(clock, TimeSpan.FromMilliseconds(500)); }
            Assert.Equal(10, SentEvents(h).Count());
            Assert.Single(h.Posts, p => p.Route == "events");
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    private static async Task AdvanceClock(Clock clock, TimeSpan duration)
    {
        while (duration > TimeSpan.Zero)
        {
            var step = duration < TimeSpan.FromMilliseconds(50) ? duration : TimeSpan.FromMilliseconds(50);
            clock.Advance(step); duration -= step; await Task.Delay(5);
        }
    }

    [Fact] public async Task NewReadyNoticesCannotOverlapAnInflightPostOrBypassRetryAfter()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0, maximum = 0, attempts = 0; long retryAt = 0;
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake,
            send: async (request, ct) =>
            {
                if (request.RequestUri!.Segments[^1] != "events") return ApprovalResponse(request);
                maximum = Math.Max(maximum, Interlocked.Increment(ref active));
                try
                {
                    if (Interlocked.Increment(ref attempts) != 1) return ApprovalResponse(request);
                    await release.Task.WaitAsync(ct); retryAt = clock.GetTimestamp();
                    return new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(60)) } };
                }
                finally { Interlocked.Decrement(ref active); }
            });
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            fake.Add(2); h.EmitAdd(2); await Pump(clock, () => Volatile.Read(ref attempts) == 1);
            fake.Add(3); h.EmitAdd(3); await AdvanceClock(clock, TimeSpan.FromSeconds(2));
            Assert.Equal(1, Volatile.Read(ref attempts)); Assert.Equal(1, Volatile.Read(ref active));
            release.SetResult(); await Until(() => h.Service.Snapshot.ErrorCode == "relayUnreachable");
            await AdvanceClock(clock, TimeSpan.FromSeconds(59)); Assert.Equal(1, Volatile.Read(ref attempts));
            await AdvanceClock(clock, TimeSpan.FromSeconds(2));
            Assert.Equal(2, Volatile.Read(ref attempts)); Assert.Equal(1, maximum);
            Assert.True(clock.GetElapsedTime(retryAt) >= TimeSpan.FromSeconds(60));
            Assert.Equal(2, SentEvents(h).Select(e => e.GetProperty("id").GetString()).Distinct().Count());
        }
        finally { release.TrySetResult(); await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task FrequentEventBatchesAllowStaggeredBindingApprovalsBeforeTheirDeadlines()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            long start = clock.GetTimestamp();
            for (int i = 2; i < 122 && h.Posts.Count(p => p.Route == "events") < 10; i++)
            { fake.Add(i); h.EmitAdd(i); await AdvanceClock(clock, TimeSpan.FromSeconds(1)); }
            Assert.Equal(10, h.Posts.Count(p => p.Route == "events"));
            Assert.True(clock.GetElapsedTime(start) < TimeSpan.FromSeconds(35));
            for (int i = 0; i < 10; i++)
            {
                fake.Add(200 + i); h.EmitAdd(200 + i);
                var bind = h.Service.Bind(Id(999 + i), "profile", UserHash, default);
                for (int tick = 0; tick < 300 && !bind.IsCompleted; tick++) await AdvanceClock(clock, TimeSpan.FromMilliseconds(50));
                Assert.True(bind.IsCompletedSuccessfully, "Event traffic must allow each staggered binding admission before its 15-second deadline.");
                Assert.True(await bind);
            }
            Assert.Equal(10, h.Posts.Count(p => p.Route == "bindings"));
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task FifteenHundredQueuedCallbacksDrainWithoutReissuingCompletedReads()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            for (int i = 2; i <= 1501; i++) { fake.Add(i); h.EmitAdd(i); }
            // A large durable burst needs real fsync time; keep the virtual two-second slice
            // representative rather than advancing a whole virtual second every five ms.
            for (int tick = 0; tick < 6000 && h.Service.Snapshot.IndexCount != 1501; tick++)
            { clock.Advance(TimeSpan.FromMilliseconds(50)); await Task.Delay(5); }
            Assert.True(h.Service.Snapshot.IndexCount == 1501, $"index={h.Service.Snapshot.IndexCount}; reads={fake.Reads.Count}; distinct={fake.Reads.Distinct().Count()}; cause={h.Service.Snapshot.ErrorCode}");
            Assert.Equal(1500, fake.Reads.Where(id => id != Id(1)).Distinct().Count());
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task CoverageQuotaReaddKeepsOriginalAndRemovalHoldAndUncoversTheService()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); using var release = new ManualResetEventSlim();
        long now = clock.GetUtcNow().ToUnixTimeSeconds(); Seed(temp.Path, now, outbox: true);
        string setup = Identity.Hash("fixture");
        using (var j = OpenAfterStop(temp.Path))
            for (int i = 0; i < State.CoverageFolderCapacity / 2000; i++)
            {
                string[] folders = Enumerable.Range(i * 2000 + 1, 2000).Select(Id).ToArray();
                string proof = Identity.Hash(string.Concat(folders));
                j.Commit(new Change { Kind = "coverage", Coverage = new(proof, folders) },
                    new() { Kind = "remove", Tombstone = new(Id(500 + i), j.State.Seq + 1, now, 1, new(Id(10000 + i), now, setup, CoverageId: proof)) });
            }
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using (var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake,
            send: (request, _) => Task.FromResult(request.RequestUri!.Segments[^1] == "events" ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : ApprovalResponse(request))))
        {
            await h.Service.StartAsync(default);
            try
            {
                await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
                fake.BlockedId = Id(1); fake.BlockOp = "get"; fake.Block = release;
                h.EmitRemove(fake.Items[Id(1)]); h.EmitAdd(1);
                await Pump(clock, () => h.Service.Snapshot.DroppedTotal >= 1);
                clock.Advance(TimeSpan.FromSeconds(601)); long barrier = clock.GetTimestamp();
                await Pump(clock, () => h.Service.Snapshot.ProgressStamp > barrier);
                Assert.DoesNotContain(SentEvents(h), e => e.GetProperty("op").GetString() == "rm");
                Assert.Empty(h.Service.CoveredLibraries); Assert.NotEqual("healthy", h.Service.Health().Health);
                await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30));
            }
            finally { release.Set(); await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
        }
        using var resumed = OpenAfterStop(temp.Path);
        Assert.Equal("pendingAdd", resumed.State.Notices[Id(100)].Stage);
        var pendingRemoval = Assert.Single(resumed.State.Notices.Values, n => n.Op == "rm"); Assert.Equal("pendingRemove", pendingRemoval.Stage);
        var model = new Model(); model.Add(1); var engine = new Engine(resumed, model, "key");
        engine.AdvanceAdds(clock.GetUtcNow().ToUnixTimeSeconds(), _ => { });
        Assert.True(Rules.Audible(resumed.State.Notices[Id(100)], clock.GetUtcNow().ToUnixTimeSeconds()));
        Assert.DoesNotContain(resumed.State.Notices.Values, n => n.Op == "rm");
        Assert.Single(resumed.State.Notices.Values, n => n.Op == "add" && n.Quiet);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task FirstReadFlapPreservesExactlyOneOriginalAlert(bool restartMidRead)
    {
        using var temp = new TempDirectory(); var clock = new Clock(); using var release = new ManualResetEventSlim();
        Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        var config = new PluginConfiguration { Enabled = true, Secret = "fixture" };
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        string? originalId = null; long receivedAt = 0;
        using (var h = new ServiceHarness(temp.Path, clock, config, compat: fake))
        {
            await h.Service.StartAsync(default);
            try
            {
                await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
                fake.Add(2); fake.BlockedId = Id(2); fake.BlockOp = "get"; fake.Block = release;
                receivedAt = clock.GetUtcNow().ToUnixTimeSeconds(); h.EmitAdd(2);
                await Pump(clock, () => fake.Entered != 0);
                if (restartMidRead)
                {
                    // Stop while the metadata call is still pending: only journaled work survives.
                    await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30));
                    using var saved = OpenAfterStop(temp.Path);
                    var pending = Assert.Single(saved.State.Notices.Values, n => n.Id == Id(2));
                    Assert.Equal("pendingAdd", pending.Stage); Assert.Equal("live", pending.Origin);
                    Assert.Equal(receivedAt, pending.FirstSeenAt); originalId = pending.EventId;
                }
                else
                {
                    clock.Advance(TimeSpan.FromSeconds(1)); h.EmitRemove(fake.Items[Id(2)]); h.EmitAdd(2);
                    long barrier = clock.GetTimestamp();
                    await Pump(clock, () => h.Service.Snapshot.ProgressStamp > barrier);
                    fake.BlockOp = null; release.Set();
                    await Pump(clock, () => SentEvents(h).Count(e => e.GetProperty("op").GetString() == "add") >= 2);
                    AssertOriginalAndRepair(SentEvents(h), receivedAt, null);
                }
            }
            finally { release.Set(); await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
        }
        if (!restartMidRead) return;
        release.Reset();
        using var resumed = new ServiceHarness(temp.Path, clock, config, compat: fake);
        await resumed.Service.StartAsync(default);
        // Queue the rest of the flap before the restarted loop can resolve metadata.
        try
        {
            await Pump(clock, () => fake.Entered >= 2);
            resumed.EmitRemove(fake.Items[Id(2)]); resumed.EmitAdd(2);
            long barrier = clock.GetTimestamp();
            await Pump(clock, () => resumed.Service.Snapshot.ProgressStamp > barrier);
            fake.BlockOp = null; release.Set();
            await Pump(clock, () => SentEvents(resumed).Count(e => e.GetProperty("op").GetString() == "add") >= 2);
            AssertOriginalAndRepair(SentEvents(resumed), receivedAt, originalId);
        }
        finally { release.Set(); await resumed.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    private static void AssertOriginalAndRepair(IEnumerable<JsonElement> events, long receivedAt, string? originalId)
    {
        var adds = events.Where(e => e.GetProperty("op").GetString() == "add").ToArray();
        var original = Assert.Single(adds, e => !e.TryGetProperty("quiet", out var quiet) || !quiet.GetBoolean());
        Assert.Equal("live", original.GetProperty("origin").GetString());
        Assert.Equal(receivedAt, original.GetProperty("firstSeenAt").GetInt64());
        if (originalId is not null) Assert.Equal(originalId, original.GetProperty("e").GetString());
        Assert.Single(adds, e => e.TryGetProperty("quiet", out var quiet) && quiet.GetBoolean());
        Assert.DoesNotContain(events, e => e.GetProperty("op").GetString() == "summary");
    }

    [Fact] public async Task StartupScanCallbacksAreRecoveryEvenWhenProcessedAfterCoverageReturns()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); using var release = new ManualResetEventSlim(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds(), binding: true);
        var fake = new CompatFake { BlockOp = "ids", Block = release, Libraries = [FixtureLibrary(0)] }; fake.Add(1); fake.Add(2);
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => fake.Entered != 0); h.EmitAdd(2);
            await Pump(clock, () => h.Service.Snapshot.IndexCount >= 2); Assert.Empty(h.Service.CoveredLibraries);
            release.Set(); await Pump(clock, () => SentEvents(h).Any(e => e.GetProperty("op").GetString() == "summary"));
            Assert.DoesNotContain(SentEvents(h), e => e.GetProperty("op").GetString() == "add");
            Assert.Single(SentEvents(h), e => e.GetProperty("op").GetString() == "summary");
        }
        finally { release.Set(); await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task HungIdsDoesNotBlockCapturedLiveWorkOrCreateASecondCensusThread()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); using var release = new ManualResetEventSlim(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            fake.BlockOp = "ids"; fake.Block = release; clock.Advance(TimeSpan.FromMinutes(16)); await Pump(clock, () => fake.Entered != 0);
            fake.Add(2); h.EmitAdd(2); await Pump(clock, () => h.Service.Snapshot.OutboxDepth > 0);
            clock.Advance(TimeSpan.FromSeconds(121));
            await Pump(clock, () => SentEvents(h).Any(e => e.GetProperty("op").GetString() == "add"));
            Assert.Equal("live", Assert.Single(SentEvents(h), e => e.GetProperty("op").GetString() == "add").GetProperty("origin").GetString());
            Assert.Equal(1, fake.Entered); Assert.Empty(h.Service.CoveredLibraries); Assert.Contains(h.Service.Snapshot.ErrorCode, new[] { "libraryStalled", "requiredCallTimeout" });
        }
        finally { release.Set(); await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task RepairedRelayResumesEventsAfterFifteenMinutesWithoutWorkerRestart()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds(), outbox: true);
        int attempts = 0; var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake, send: async (request, ct) =>
        {
            if (request.RequestUri!.Segments[^1] != "events") return ApprovalResponse(request);
            if (Interlocked.Increment(ref attempts) == 1) return new(HttpStatusCode.Unauthorized);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { accepted = json.RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("e").GetString()).ToArray() })) };
        });
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => attempts == 1 && h.Service.Snapshot.ErrorCode == "unauthorized"); string boot = h.Service.Snapshot.BootId;
            clock.Advance(TimeSpan.FromMinutes(14)); await Task.Delay(20); Assert.Equal(1, attempts);
            clock.Advance(TimeSpan.FromMinutes(1)); await Pump(clock, () => attempts == 2 && h.Service.Snapshot.OutboxDepth == 0);
            Assert.Equal(boot, h.Service.Snapshot.BootId); Assert.False(h.Service.ExecuteTask!.IsCompleted);
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task IndependentHeartbeatReportsStaleLoopWithBlockedSenderAndKnownCounters()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds(), outbox: true);
        var blocked = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake,
            send: (request, ct) => request.RequestUri!.Segments[^1] == "events" ? blocked.Task.WaitAsync(ct) : Task.FromResult(ApprovalResponse(request)));
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Posts.Any(p => p.Route == "events")); clock.Advance(TimeSpan.FromMinutes(10));
            await Pump(clock, () => h.Posts.Where(p => p.Route == "heartbeat").Any(p => { using var j = JsonDocument.Parse(p.Body); return j.RootElement.GetProperty("progressAge").GetInt64() > 300; }));
            Assert.Equal("not", h.Service.Health().Health); Assert.Equal(1, h.Service.Snapshot.OutboxDepth);
        }
        finally { blocked.TrySetResult(new(HttpStatusCode.ServiceUnavailable)); await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public void ElapsedSliceBudgetStopsMetadataAndRemovalWorkBeforeTraversingTheQueue()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var m = new Model(); var e = new Engine(j, m, "key");
        for (int i = 1; i <= 20; i++) { m.Add(i); e.QueueAdd(Id(i), "Movie", Id(100 + i), 1000, Setup); }
        int checks = 0; e.BudgetAvailable = () => ++checks <= 2; e.AdvanceAdds(1001, _ => { });
        Assert.Equal(2, j.State.Notices.Values.Count(n => n.Stage == "outbox")); Assert.Equal(18, j.State.Notices.Values.Count(n => n.Stage == "pendingAdd"));
    }

    [Fact] public async Task UpdatedCallbackRunsReadinessBeforeThirtySecondBackstop()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            fake.ReadyValue = false; fake.Add(2); h.EmitAdd(2); await Pump(clock, () => fake.Reads.Contains(Id(2)));
            fake.ReadyValue = true; h.EmitUpdate(2); long start = clock.GetTimestamp();
            await Pump(clock, () => h.Service.Snapshot.OutboxDepth > 0);
            Assert.True(clock.GetElapsedTime(start) < TimeSpan.FromSeconds(30));
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [WindowsFact] public async Task RealSharingViolationDuringMigrationReopensAfterLockRelease()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        using var blocker = new FileStream(Path.Combine(temp.Path, "journal.ndjson"), FileMode.Open, FileAccess.Read, FileShare.None);
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration(), retry: (_, ct) => Task.Delay(10, ct));
        await h.Service.StartAsync(default);
        try
        {
            await Until(() => h.Service.Snapshot.ErrorCode == "stateUnavailable"); blocker.Dispose();
            await Pump(clock, () => !h.Service.Snapshot.StorageUnavailable); Assert.False(h.Service.ExecuteTask!.IsCompleted);
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task DelayedAdditionReadCannotResurrectAnItemRemovedBeforeItCompletes()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); using var release = new ManualResetEventSlim(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            fake.Add(2); var removed = fake.Items[Id(2)]; fake.BlockOp = "get"; fake.Block = release; fake.BlockedId = Id(2); h.EmitAdd(2);
            await Pump(clock, () => fake.Entered != 0); fake.Items.TryRemove(Id(2), out _); h.EmitRemove(removed);
            clock.Advance(TimeSpan.FromSeconds(1)); await Until(() => h.Service.Snapshot.ProgressStamp == clock.GetTimestamp());
            release.Set(); await Until(() => fake.Returned != 0);
            for (int i = 0; i < 90; i++) { clock.Advance(TimeSpan.FromSeconds(1)); await Task.Delay(5); }
            await Until(() => h.Service.Snapshot.ProgressStamp == clock.GetTimestamp());
            Assert.Equal(1, h.Service.Snapshot.IndexCount); Assert.DoesNotContain(SentEvents(h), e => e.GetProperty("op").GetString() == "add");
        }
        finally { release.Set(); await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task MoreThanTwentyExpiredSetupsAcrossRestartsCannotPoisonTheWorker()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); var config = new PluginConfiguration { Enabled = true, Secret = "fixture-0" };
        for (int generation = 0; generation < 22; generation++)
        {
            config.Secret = "fixture-" + generation; clock.Advance(TimeSpan.FromDays(2));
            using var h = new ServiceHarness(temp.Path, clock, config, retry: (_, ct) => Task.Delay(10, ct));
            await h.Service.StartAsync(default);
            try { await Pump(clock, () => h.Service.Snapshot.ProgressStamp == clock.GetTimestamp() && !h.Service.Snapshot.StorageUnavailable && h.Service.Snapshot.StateBytes > 0); }
            finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
        }
        using var j = OpenAfterStop(temp.Path);
        Assert.Single(j.State.Recoveries); Assert.Contains(Identity.Hash(config.Secret), j.State.Recoveries.Keys);
    }

    [Fact] public async Task ThirtyMinuteVirtualSoakSurvivesSharingFailuresRelay5xxAndBlockedCensus()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); using var release = new ManualResetEventSlim(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds(), binding: true);
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)], BlockOp = "ids", Block = release }; fake.Add(1);
        int opens = 0, minute = 0, failedPosts = 0;
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake,
            factory: (path, root, token, owner) => ++opens <= 2 ? throw new IOException("private-state-path", unchecked((int)0x80070020)) : new Journal(path, root, token, TimeSpan.FromSeconds(30), owner, versioned: true),
            retry: (_, ct) => Task.Delay(1, ct), send: async (request, ct) =>
            {
                if (request.RequestUri!.Segments[^1] != "events") return ApprovalResponse(request);
                if (Volatile.Read(ref minute) < 15) { Interlocked.Increment(ref failedPosts); return new(HttpStatusCode.ServiceUnavailable) { Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(60)) } }; }
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { accepted = json.RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("e").GetString()).ToArray() })) };
            });
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => fake.Entered != 0); fake.Add(2); h.EmitAdd(2);
            for (minute = 1; minute <= 30; minute++)
            {
                clock.Advance(TimeSpan.FromMinutes(1)); if (minute == 20) release.Set();
                await Task.Delay(15);
            }
            await Pump(clock, () => SentEvents(h).Any(e => e.GetProperty("op").GetString() == "summary") && h.Service.Snapshot.OutboxDepth == 0 && h.Service.CoveredLibraries.Contains(Id(8)));
            Assert.Equal(3, opens); Assert.True(failedPosts > 0); Assert.InRange(h.Posts.Count(p => p.Route == "heartbeat"), 3, 12);
            Assert.DoesNotContain(SentEvents(h), e => e.GetProperty("op").GetString() == "add");
            Assert.Single(SentEvents(h).Where(e => e.GetProperty("op").GetString() == "summary").Select(e => e.GetProperty("e").GetString()).Distinct());
        }
        finally { release.Set(); await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task ThreeHourScanNeverPromotesItsDiscoveryToLive()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); using var release = new ManualResetEventSlim(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds(), binding: true);
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)));
            fake.Add(2); fake.BlockedId = Id(2); fake.BlockOp = "get"; fake.Block = release; clock.Advance(TimeSpan.FromMinutes(16));
            await Pump(clock, () => fake.Entered != 0); clock.Advance(TimeSpan.FromHours(3));
            await Pump(clock, () => h.Service.Snapshot.ErrorCode == "jellyfinStalled"); release.Set();
            await Pump(clock, () => SentEvents(h).Any(e => e.GetProperty("op").GetString() == "summary"));
            Assert.DoesNotContain(SentEvents(h), e => e.GetProperty("op").GetString() == "add");
        }
        finally { release.Set(); await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task DroppedCallbacksUncoverAtReceiptAndHeartbeatAcknowledgesOnlyReportedDrops()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds(), binding: true);
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8))); fake.Add(2); fake.Add(3);
            for (int i = 0; i <= State.Capacity; i++) h.EmitAdd(2);
            Assert.Empty(h.Service.CoveredLibraries); h.EmitAdd(3);
            await Pump(clock, () => h.Service.Snapshot.Dropped >= 2 && h.Service.Snapshot.IndexCount == 3);
            await Pump(clock, () => SentEvents(h).Any(e => e.GetProperty("op").GetString() == "summary"));
            Assert.DoesNotContain(SentEvents(h), e => e.GetProperty("op").GetString() == "add" && e.GetProperty("id").GetString() == Id(3));
            clock.Advance(TimeSpan.FromMinutes(10)); await Pump(clock, () => h.Service.Snapshot.Dropped == 0);
            Assert.Contains(h.Posts.Where(p => p.Route == "heartbeat"), p => { using var json = JsonDocument.Parse(p.Body); return json.RootElement.GetProperty("droppedSinceLast").GetInt64() >= 2; });
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Theory] [InlineData(-3600)] [InlineData(3600)]
    public async Task WallClockStepsFoldPendingLiveWorkWithoutRefreshingItsObservation(int seconds)
    {
        using var temp = new TempDirectory(); var clock = new Clock(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds(), binding: true, outbox: true);
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1); int events = 0;
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake,
            send: (request, _) => Task.FromResult(request.RequestUri!.Segments[^1] == "events" ? (Interlocked.Increment(ref events) > 0 ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : throw new InvalidOperationException()) : ApprovalResponse(request)));
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => events == 1 && h.Service.Snapshot.ErrorCode == "unauthorized");
            long first = Assert.Single(SentEvents(h)).GetProperty("firstSeenAt").GetInt64();
            clock.Jump(TimeSpan.FromSeconds(seconds)); clock.Advance(TimeSpan.FromSeconds(1));
            await Pump(clock, () => h.Service.Snapshot.ProgressStamp == clock.GetTimestamp());
            await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30));
            using var j = OpenAfterStop(temp.Path);
            var original = j.State.Notices[Id(100)]; Assert.True(original.Folded || original.EnqueuedSeq <= j.State.Health.QuietThroughSeq); Assert.Equal(first, original.FirstSeenAt); Assert.Equal("live", original.Origin); Assert.False(Rules.Audible(original, clock.GetUtcNow().ToUnixTimeSeconds()));
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public void ProvenanceCannotBeRefreshedAndSetupPruningRollsBackAtomically()
    {
        var s = new State(); s.Apply(new() { Kind = "notice", Notice = Event() with { SetupHash = Setup } });
        Assert.Throws<InvalidDataException>(() => s.Apply(new() { Kind = "notice", Notice = s.Notices[Id(1)] with { FirstSeenAt = 200 } }));
        Assert.Throws<InvalidDataException>(() => s.Apply(new() { Kind = "notice", Notice = s.Notices[Id(1)] with { Origin = "recovery" } }));
        s.Apply(new() { Kind = "binding", Binding = new(Id(999), "profile", UserHash, Setup) });
        s.Apply(new() { Kind = "recovery", Recovery = new(Id(1000), Setup, 1000) });
        s.Apply(new() { Kind = "recoveryItem", RecoveryItem = new(Id(100), Id(1000), Setup) });
        Assert.Throws<InvalidDataException>(() => s.Transaction([new() { Kind = "unsetup", Key = Setup }, new() { Kind = "health", Health = new(Dropped: -1) }]));
        Assert.Single(s.Notices); Assert.Single(s.Bindings); Assert.Single(s.Recoveries); Assert.Single(s.RecoveryItems);
        s.Apply(new() { Kind = "unsetup", Key = Setup }); Assert.Empty(s.Notices); Assert.Empty(s.Bindings); Assert.Empty(s.Recoveries); Assert.Empty(s.RecoveryItems);
    }

    [Fact] public async Task RemovalCensusRetainsItsCursorWhenExistingTitlesMovedToAnotherFolder()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        using (var j = new Journal(temp.Path))
        {
            j.State.Apply(new() { Kind = "library", Library = FixtureLibrary(0) });
            for (int i = 1; i <= 40; i++) j.State.Apply(new() { Kind = "title", Title = new(Id(i), "Movie", [Id(8)], null, 1, 0) });
            j.Compact();
        }
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)], CensusIds = [], DescribeFolders = [Id(9)] };
        for (int i = 1; i <= 40; i++) fake.Add(i);
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try { await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8))); }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
        using var restored = OpenAfterStop(temp.Path);
        Assert.All(restored.State.Index.Values, t => Assert.Equal(new[] { Id(9) }, t.Folders));
    }

    [Fact] public async Task FailedInventoryCannotBeMadeHealthyByScanningOnlyPreviouslyKnownLibraries()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)) && h.Service.Health().Health == "healthy");
            fake.FailInventory = true; clock.Advance(TimeSpan.FromMinutes(2));
            await Pump(clock, () => h.Service.Snapshot.ErrorCode == "inventoryIncomplete");
            clock.Advance(TimeSpan.FromMinutes(31));
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)) && h.Service.Snapshot.ProgressStamp == clock.GetTimestamp());
            Assert.Equal("not", h.Service.Health().Health); Assert.NotNull(h.Service.Snapshot.UncoveredStamp); Assert.Equal("inventoryIncomplete", h.Service.Snapshot.ErrorCode);
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task HeartbeatRefreshesVerifiedAdminsWhileTheProcessingLoopIsBlocked()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds(), outbox: true);
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        var blocked = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake,
            send: (request, ct) => request.RequestUri!.Segments[^1] == "events" ? blocked.Task.WaitAsync(ct) : Task.FromResult(ApprovalResponse(request)));
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Posts.Any(p => p.Route == "events"));
            fake.AdminHashes = ["abcdef1234567890"]; clock.Advance(TimeSpan.FromMinutes(10));
            await Pump(clock, () => h.Posts.Count(p => p.Route == "heartbeat") >= 2);
            using var last = JsonDocument.Parse(h.Posts.Last(p => p.Route == "heartbeat").Body);
            Assert.Equal(new[] { "abcdef1234567890" }, last.RootElement.GetProperty("adminUserHashes").EnumerateArray().Select(v => v.GetString()));
        }
        finally { blocked.TrySetResult(new(HttpStatusCode.ServiceUnavailable)); await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task AnUncoveredReceiptCannotBePromotedByMovingBeforeFolderResolution()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); using var release = new ManualResetEventSlim(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds(), binding: true);
        var b = new Library(Identity.Hash("other"), Id(9), [], true, true);
        string rootA = Path.Combine(Path.GetTempPath(), "jellysee-fixture-library"), rootB = Path.Combine(Path.GetTempPath(), "jellysee-other-library");
        var fake = new CompatFake { Libraries = [FixtureLibrary(0), b], BlockOp = "ids", BlockedLibrary = Id(9), Block = release, Roots = [new(Id(8), rootA), new(Id(9), rootB)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8)) && fake.Entered != 0);
            fake.Add(2); fake.Items[Id(2)].Path = Path.Combine(rootB, "2.mkv"); h.EmitAdd(2); fake.Items[Id(2)].Path = Path.Combine(rootA, "2.mkv");
            await Pump(clock, () => h.Service.Snapshot.IndexCount == 2); clock.Advance(TimeSpan.FromMinutes(10));
            await Pump(clock, () => SentEvents(h).Any(e => e.GetProperty("op").GetString() == "summary"));
            Assert.DoesNotContain(SentEvents(h), e => e.GetProperty("op").GetString() == "add");
        }
        finally { release.Set(); await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task CachedSummaryEntitlementKeepsItsActualEvaluationTimestampOnTheWire()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path);
        var clock = new Clock(); var fake = new CompatFake(); fake.Add(1); Bound(j);
        using var lanes = new LibraryLanes(fake, "key", clock);
        var e = new Engine(j, lanes, "key");
        FillRecovery(j, 1); e.AdvanceRecovery(Setup, 1001, true);
        var summary = Assert.Single(j.State.Notices.Values);
        Dictionary<string, Engine.Evidence> evidence = new() { [summary.OutageId!] = e.SummaryEvidence(summary, 1001) };
        using var release = new ManualResetEventSlim();
        fake.BlockOp = "get"; fake.BlockedId = Id(1); fake.Block = release;
        async Task Queue(long now)
        {
            release.Reset();
            try { Assert.Throws<LibraryPendingException>(() => lanes.Handoff(Setup, [summary], evidence, now)); }
            finally { release.Set(); }
            await lanes.Live.CallAsync(() => true, default);
        }
        await Queue(1001);
        clock.Advance(TimeSpan.FromSeconds(99));
        var batch = lanes.Handoff(Setup, [summary], evidence, 1100);
        Assert.Equal(1001, e.ApplyDecision(batch.Decisions.Single(), batch.At, 1100)!.At);
        await Queue(1100);
        clock.Advance(TimeSpan.FromSeconds(1202));
        Assert.Throws<LibraryPendingException>(() => lanes.Handoff(Setup, [summary], evidence, 2302));
        Assert.Equal(2303, (await e.Submit(lanes, summary, 2303))!.At);
    }

    [Theory] [InlineData(-3600, false)] [InlineData(3600, false)] [InlineData(-3600, true)] [InlineData(3600, true)]
    public async Task ClockCorrectionAndCredentialRotationInEitherOrderRetainTheOldSetup(int correction, bool rotationFirst)
    {
        using var temp = new TempDirectory(); var clock = new Clock(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds(), binding: true, outbox: true);
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        var config = new PluginConfiguration { Enabled = true, Secret = "fixture" };
        using var h = new ServiceHarness(temp.Path, clock, config, compat: fake, send: (request, _) => Task.FromResult(request.RequestUri!.Segments[^1] == "events" ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : ApprovalResponse(request)));
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Posts.Any(p => p.Route == "events"));
            if (!rotationFirst) clock.Jump(TimeSpan.FromSeconds(correction));
            config.RetiredSecrets = Credentials.Rotate(config, "rotated", clock.GetUtcNow().ToUnixTimeSeconds()); config.Secret = "rotated";
            if (rotationFirst) { await Pump(clock, () => h.Service.Snapshot.SetupHash == Identity.Hash("rotated")); clock.Jump(TimeSpan.FromSeconds(correction)); }
            clock.Advance(TimeSpan.FromSeconds(1)); await Pump(clock, () => h.Service.Snapshot.SetupHash == Identity.Hash("rotated") && h.Service.Snapshot.ProgressStamp == clock.GetTimestamp());
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
        using var j = OpenAfterStop(temp.Path);
        Assert.Contains(j.State.Bindings.Values, b => b.SetupHash == Identity.Hash("fixture")); Assert.Contains(Identity.Hash("fixture"), j.State.Recoveries.Keys);
    }

    [Fact] public void FutureRetirementIsPreservedUntilExpiryCanBeEstablished()
    {
        var old = new PluginConfiguration { Secret = "current", RetiredSecrets = [new() { Secret = "retained", RetiredAt = 10000 }] };
        Assert.Contains(Identity.Hash("retained"), Credentials.Available(old, 6400).Keys);
        var retained = Credentials.Rotate(old, "next", 6400); Assert.Contains(retained, c => c.Secret == "retained");
        Assert.DoesNotContain(Identity.Hash("retained"), Credentials.Available(old, 96400).Keys);
    }

    [Theory] [InlineData("quiet")] [InlineData("recovery")] [InlineData("expired")]
    public void QuietRecoveryOrExpiredRemovalCannotSilenceAnAudibleBulkWindow(string disposition)
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var e = new Engine(j, new Model(), "key");
        long added = disposition == "expired" ? 1500 : 1000, now = disposition == "expired" ? 2801 : 1601;
        for (int i = 1; i <= 201; i++) e.Put(Event(i) with { Op = "rm", Stage = "pendingRemove", Folders = [Id(8)], QueuedAt = added, SetupHash = Setup });
        e.Put(Event(202) with { Op = "rm", Stage = "pendingRemove", Folders = [Id(8)], QueuedAt = 1000, SetupHash = Setup, Quiet = disposition == "quiet", Origin = disposition == "recovery" ? "recovery" : "live" });
        e.AdvanceRemovals(now, _ => { });
        var bulk = Assert.Single(j.State.Notices.Values, n => n.Op == "rmbulk"); Assert.Equal(201, bulk.Count); Assert.True(Rules.Audible(bulk, now));
        Assert.True(Assert.Single(j.State.Notices.Values, n => n.Op == "rm").Quiet);
        j.Compact();
    }

    [Fact] public void LargeValidRecoverySnapshotReplaysWithinTheProductionInitializationDeadline()
    {
        using var temp = new TempDirectory();
        using (var j = new Journal(temp.Path))
        {
            j.Commit(new Change { Kind = "recovery", Recovery = new(Id(999999), Setup, 1000) });
            for (int i = 1; i <= 40000; i++) { var item = new RecoveryItem(Id(i), Id(999999), Setup); j.State.RecoveryItems.Add(item.Key, item); }
            j.Compact();
        }
        using var reopened = new Journal(temp.Path); Assert.Equal(40000, reopened.State.RecoveryItems.Count); Assert.False(reopened.RecoveredCorruption);
    }

    [Fact] public async Task ProductionRemovalCacheCannotRefreshARevokedGrantIntoASecondFreshnessWindow()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var clock = new Clock(); var fake = new CompatFake();
        using var lanes = new LibraryLanes(fake, "key", clock); var e = new Engine(j, lanes, "key"); long at = clock.GetUtcNow().ToUnixTimeSeconds();
        await Poll(() => lanes.Audience(null, [Id(8)], at)); clock.Advance(TimeSpan.FromMinutes(19));
        e.Put(Event(100) with { Op = "rm", Stage = "pendingRemove", Folders = [Id(8)], QueuedAt = at + 540, SetupHash = Setup });
        e.AdvanceRemovals(at + 1140, _ => { }); var removal = j.State.Notices[Id(100)]; Assert.Equal(at, removal.At);
        fake.AudienceAllowed = false; clock.Advance(TimeSpan.FromMinutes(15)); Notice? result = removal;
        result = await e.Submit(lanes, removal, at + 2040); Assert.Null(result); Assert.Equal(2, fake.AudienceCalls);
    }

    [Fact] public void RunningRefreshMediaLibraryTaskUsesJellyfinsActualScheduledTaskKey()
    {
        bool running = true;
        using var lanes = new LibraryLanes(new CompatFake(), "key", new Clock(), RefreshTasks(() => running));
        Assert.True(lanes.ScanRunning); running = false; Assert.False(lanes.ScanRunning);
    }

    private static TaskResult FinishedScan(Clock clock) => new()
    {
        Status = TaskCompletionStatus.Completed,
        StartTimeUtc = clock.GetUtcNow().UtcDateTime.AddHours(-1),
        EndTimeUtc = clock.GetUtcNow().UtcDateTime.AddMinutes(-30)
    };

    private static ITaskManager RefreshTasks(Func<bool> running, Action<Action>? onCompletion = null,
        Action<Action>? onStart = null, Func<TaskCompletionStatus>? result = null, Func<double?>? progress = null,
        Func<TaskState>? state = null, Func<TaskResult?>? last = null, Func<TaskResult?>? run = null)
    {
        var task = Proxy<IScheduledTask>((method, _) => method.Name == "get_Key" ? "RefreshLibrary" : throw new InvalidOperationException());
        var worker = Proxy<IScheduledTaskWorker>((method, _) => method.Name switch { "get_ScheduledTask" => task, "get_CurrentProgress" => progress?.Invoke(), "get_LastExecutionResult" => last?.Invoke(), "get_State" => state?.Invoke() ?? (running() ? TaskState.Running : TaskState.Idle), _ => throw new InvalidOperationException() });
        return Proxy<ITaskManager>((method, args) =>
        {
            if (method.Name == "get_ScheduledTasks") return new[] { worker };
            if (method.Name == "add_TaskExecuting")
                onStart?.Invoke(() => ((EventHandler<Jellyfin.Data.Events.GenericEventArgs<IScheduledTaskWorker>>)args![0]!)(null, new(worker)));
            if (method.Name == "add_TaskCompleted")
                onCompletion?.Invoke(() => ((EventHandler<TaskCompletionEventArgs>)args![0]!)(null,
                    // By default the run began after the fixture libraries existed.
                    new(worker, run?.Invoke() ?? new() { Status = result?.Invoke() ?? TaskCompletionStatus.Completed,
                        StartTimeUtc = DateTime.UnixEpoch.AddDays(1), EndTimeUtc = DateTime.MaxValue })));
            return null;
        });
    }

    [Fact] public async Task CensusReadinessCacheCannotPostponeTheFifteenMinuteFallback()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path); var clock = new Clock(); var fake = new CompatFake { ReadyValue = false }; fake.Add(1);
        using var lanes = new LibraryLanes(fake, "key", clock); var e = new Engine(j, lanes, "key"); long at = clock.GetUtcNow().ToUnixTimeSeconds();
        e.QueueAdd(Id(1), "Movie", Id(100), at, Setup); clock.Advance(TimeSpan.FromSeconds(899));
        await Poll(() => lanes.Read(Id(1), at + 899, at + 899)); clock.Advance(TimeSpan.FromSeconds(1));
        await Until(() => { e.AdvanceAdds(at + 900, _ => { }); return j.State.Notices[Id(100)].Stage == "outbox"; });
        Assert.Equal(at, j.State.Notices[Id(100)].FirstSeenAt);
    }

    [Theory] [InlineData(-3600)] [InlineData(3600)]
    public async Task CorrectingAnInitiallyWrongClockRebasesNewWireObservationsWithoutRestart(int error)
    {
        using var temp = new TempDirectory(); var clock = new Clock(); clock.Jump(TimeSpan.FromSeconds(error)); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8))); clock.Jump(TimeSpan.FromSeconds(-error)); long corrected = clock.GetUtcNow().ToUnixTimeSeconds();
            clock.Advance(TimeSpan.FromSeconds(1)); await Pump(clock, () => h.Service.Snapshot.ProgressStamp == clock.GetTimestamp() && h.Service.CoveredLibraries.Contains(Id(8)));
            fake.Add(2); h.EmitAdd(2); await Pump(clock, () => SentEvents(h).Any(e => e.GetProperty("op").GetString() == "add"));
            var addition = Assert.Single(SentEvents(h), e => e.GetProperty("op").GetString() == "add");
            Assert.InRange(addition.GetProperty("firstSeenAt").GetInt64(), corrected, corrected + 240); Assert.InRange(addition.GetProperty("at").GetInt64(), corrected, corrected + 240);
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Theory] [InlineData(1)] [InlineData(500)]
    public async Task BindingRetentionHasNoPerUserLimitAndRejectsIdentityReplacement(int victims)
    {
        using var temp = new TempDirectory(); var clock = new Clock(); string setup = Identity.Hash("fixture"), attacker = "bbbbbbbbbbbbbbbb";
        using (var j = new Journal(temp.Path))
        {
            for (int i = 0; i < victims; i++) j.State.Apply(new() { Kind = "binding", Binding = new(Id(1000 + i), "victim-" + i, UserHash, setup, i) });
            j.Compact();
        }
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }); await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.Snapshot.Bindings.Length == victims && h.Service.Snapshot.StateBytes > 0);
            for (int i = 0; i < (victims == 500 ? 1 : 70); i++)
            {
                var bind = h.Service.Bind(Id(100000 + i), "attacker-" + i, attacker, default); await Pump(clock, () => bind.IsCompleted);
                Assert.True(await bind);
            }
            await Pump(clock, () => h.Service.Snapshot.ProgressStamp == clock.GetTimestamp());
            Assert.Equal(victims == 500 ? 499 : victims, h.Service.Snapshot.Bindings.Count(b => b.UserHash == UserHash)); Assert.Equal(victims == 500 ? 1 : 70, h.Service.Snapshot.Bindings.Count(b => b.UserHash == attacker));
            var replace = h.Service.Bind(Id(1000 + victims - 1), "attacker", attacker, default); await Pump(clock, () => replace.IsCompleted); Assert.False(await replace);
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Theory] [InlineData(false, false, false)] [InlineData(true, false, false)] [InlineData(false, true, false)] [InlineData(true, true, false)]
    [InlineData(false, true, true)] [InlineData(true, true, true)]
    public async Task ContinuousRebindingCannotStrandAnotherUsersBindingOrEvents(bool summary, bool newRegistrations, bool atCapacity)
    {
        using var temp = new TempDirectory(); var clock = new Clock(); long now = clock.GetUtcNow().ToUnixTimeSeconds();
        string setup = Identity.Hash("fixture"), attacker = "bbbbbbbbbbbbbbbb";
        Seed(temp.Path, now);
        using (var j = OpenAfterStop(temp.Path))
        {
            for (int i = 0; i < (atCapacity ? 499 : 64); i++) j.Commit(new Change { Kind = "binding", Binding = new(Id(1000 + i), "victim", attacker, setup, now, j.State.Seq + 1) });
            j.Commit(new Change { Kind = "binding", Binding = new(Id(999), "victim", UserHash, setup, now, j.State.Seq + 1) });
            var e = new Engine(j, new Model(), "key");
            if (summary)
            {
                var recovery = e.BeginRecovery(setup, now - 301);
                j.Commit(new Change { Kind = "recovery", Recovery = recovery with { Complete = true, Emitted = true, HasAddition = true } },
                    new() { Kind = "recoveryItem", RecoveryItem = new(Id(1), recovery.Id, setup) });
                e.Put(new Notice { EventId = Id(100), Op = "summary", Stage = "outbox", SetupHash = setup, QueuedAt = now - 300, FirstSeenAt = now - 300, At = now,
                    OutageStart = now - 301, OutageId = recovery.Id, Profile = "victim", PresentationKey = Identity.PresentationKey("key", "victim") });
            }
            else e.Put(Event(100) with { Id = Id(1), SetupHash = setup, QueuedAt = now - 300, FirstSeenAt = now - 300, At = now, Audience = [UserHash] });
        }
        ServiceHarness? running = null; bool victimReported = false; int generation = 0; var refreshes = new ConcurrentBag<Task<bool>>();
        var fake = new CompatFake { Libraries = [FixtureLibrary(now)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake, send: async (request, ct) =>
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            if (request.RequestUri!.Segments[^1] == "bindings")
            {
                victimReported |= json.RootElement.GetProperty("bindings").EnumerateArray().Any(b => b.GetProperty("registration").GetString() == Id(999));
                int offset = newRegistrations ? 64 * ++generation : 0;
                for (int i = 0; i < 64; i++) refreshes.Add(running!.Service.Bind(Id(1000 + offset + i), "victim", attacker, default));
            }
            return ApprovalResponse(request);
        });
        running = h; await h.Service.StartAsync(default);
        try { await Pump(clock, () => victimReported && SentEvents(h).Any()); Assert.Equal(summary ? "summary" : "add", Assert.Single(SentEvents(h)).GetProperty("op").GetString()); }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); await Task.WhenAll(refreshes).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task RetainedSetupStillSubmitsItsSummaryAfterRotationAndAnExpiredAddition()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds(), binding: true, outbox: true);
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1); var config = new PluginConfiguration { Enabled = true, Secret = "fixture" };
        bool repaired = false; var submittedWith = new ConcurrentQueue<string>();
        using var h = new ServiceHarness(temp.Path, clock, config, compat: fake, send: async (request, ct) =>
        {
            if (request.RequestUri!.Segments[^1] != "events") return ApprovalResponse(request);
            if (!repaired) return new(HttpStatusCode.Unauthorized);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            if (json.RootElement.GetProperty("events").EnumerateArray().Any(e => e.GetProperty("op").GetString() == "summary")) submittedWith.Enqueue(request.Headers.Authorization!.Parameter!);
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { accepted = json.RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("e").GetString()).ToArray() })) };
        });
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Posts.Any(p => p.Route == "events")); config.RetiredSecrets = Credentials.Rotate(config, "rotated", clock.GetUtcNow().ToUnixTimeSeconds()); config.Secret = "rotated"; repaired = true;
            clock.Advance(TimeSpan.FromMinutes(31)); await Pump(clock, () => !submittedWith.IsEmpty);
            Assert.Equal("fixture", Assert.Single(submittedWith)); Assert.Single(SentEvents(h), e => e.GetProperty("op").GetString() == "summary");
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Theory] [InlineData(true, -3600)] [InlineData(true, 3600)] [InlineData(false, -3600)] [InlineData(false, 3600)]
    public async Task ClockCorrectionsDuringInitializationOrBackoffAreNotAbsorbedByAReopen(bool initialization, int error)
    {
        using var temp = new TempDirectory(); var clock = new Clock(); clock.Jump(TimeSpan.FromSeconds(error)); Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds());
        using var release = new ManualResetEventSlim(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); int opens = 0;
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake,
            factory: (path, root, token, owner) =>
            {
                if (++opens == 1)
                {
                    if (!initialization) throw new IOException("private-state-path");
                    entered.TrySetResult(); release.Wait();
                }
                return new Journal(path, root, token, TimeSpan.FromSeconds(30), owner, versioned: true);
            }, retry: (_, ct) => { entered.TrySetResult(); return Task.Run(() => release.Wait(ct), ct); });
        await h.Service.StartAsync(default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30)); clock.Jump(TimeSpan.FromSeconds(-error)); long corrected = clock.GetUtcNow().ToUnixTimeSeconds(); release.Set();
            await Pump(clock, () => h.Service.CoveredLibraries.Contains(Id(8))); fake.Add(2); h.EmitAdd(2);
            await Pump(clock, () => SentEvents(h).Any(e => e.GetProperty("op").GetString() == "add"));
            Assert.InRange(Assert.Single(SentEvents(h), e => e.GetProperty("op").GetString() == "add").GetProperty("firstSeenAt").GetInt64(), corrected, corrected + 240);
        }
        finally { release.Set(); await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task BindWaitsForRelayAcceptanceAndFailureIsRetryable()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool fail = true, entered = false;
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" },
            send: async (request, ct) => {
                if (request.RequestUri!.Segments[^1] != "bindings") return ApprovalResponse(request);
                entered = true; await release.Task.WaitAsync(ct);
                return fail ? new(HttpStatusCode.ServiceUnavailable) : ApprovalResponse(request);
            });
        await h.Service.StartAsync(default);
        try
        {
            var controller = Controller(h.Service, Guid.ParseExact(Id(1), "N"));
            var bind = controller.Bind(new(Id(100), "profile"), default);
            await Pump(clock, () => entered);
            Assert.False(bind.IsCompleted);
            release.SetResult(); await Pump(clock, () => bind.IsCompleted);
            Assert.Equal(503, Assert.IsType<StatusCodeResult>(await bind).StatusCode);
            fail = false; clock.Advance(TimeSpan.FromMinutes(2));
            var retry = controller.Bind(new(Id(100), "profile"), default);
            await Pump(clock, () => retry.IsCompleted); Assert.IsType<OkResult>(await retry);
        }
        finally { release.TrySetResult(); await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task SixtyFiveProfilesSurviveBindingAndRestartAndAllHaveEntitledSummaries()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        string setup = Identity.Hash("fixture");
        using (var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }))
        {
            await h.Service.StartAsync(default);
            try
            {
                for (int i = 0; i < 65; i++)
                {
                    var bind = h.Service.Bind(Id(1000 + i), "profile-" + i, UserHash, default);
                    await Pump(clock, () => bind.IsCompleted); Assert.True(await bind);
                    clock.Advance(TimeSpan.FromSeconds(61)); // respect the shared relay budget
                }
                await Pump(clock, () => h.Service.Snapshot.Bindings.Length == 65);
            }
            finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
        }
        using var j = OpenAfterStop(temp.Path);
        Assert.Equal(65, j.State.Bindings.Count);
        var model = new Model(); model.Add(1);
        long now = clock.GetUtcNow().ToUnixTimeSeconds(); var engine = new Engine(j, model, Identity.ServerKey("fixture"));
        engine.BeginRecovery(setup, now); engine.QueueAdd(Id(1), "Movie", Id(100), now, setup, "recovery");
        engine.AdvanceAdds(now + 1, _ => { });
        foreach (var n in j.State.Notices.Values.ToArray()) engine.Prepare(n, now + 2);
        engine.AdvanceRecovery(setup, now + 2, true);
        var summaries = j.State.Notices.Values.Where(n => n.Op == "summary").ToArray();
        Assert.Equal(65, summaries.Select(n => n.Profile).Distinct().Count());
        var fake = new CompatFake(); fake.Add(1);
        using var lanes = new LibraryLanes(fake, "key", clock);
        var sender = new Engine(j, lanes, Identity.ServerKey("fixture"));
        foreach (var n in summaries)
            Assert.Equal(new[] { UserHash }, (await sender.Submit(lanes, n, now + 2))!.Audience);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task AtCapacityEvictsStaleBeforeOldestCurrent(bool stale)
    {
        using var temp = new TempDirectory(); var clock = new Clock(); string setup = Identity.Hash("fixture");
        using (var j = new Journal(temp.Path))
        {
            for (int i = 0; i < 500; i++) j.State.Apply(new Change { Kind = "binding", Binding = new(Id(1000 + i), "p" + i, UserHash, setup, i, i + 1) });
            j.Compact();
        }
        var roster = Enumerable.Range(0, 500).Where(i => !stale || i != 200).Select(i => Id(1000 + i)).ToArray();
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" },
            send: (request, _) => {
                using var json = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                if (request.RequestUri!.Segments[^1] != "bindings") return Task.FromResult(ApprovalResponse(request));
                var accepted = json.RootElement.GetProperty("bindings").EnumerateArray().Select(b => b.GetProperty("registration").GetString()).ToArray();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { currentRegistrations = RosterKeys(request, roster), accepted })) });
            });
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.Snapshot.Bindings.Length == 500);
            var bind = h.Service.Bind(Id(9999), "new", UserHash, default); await Pump(clock, () => bind.IsCompleted); Assert.True(await bind);
            await Pump(clock, () => h.Service.Snapshot.Bindings.Any(b => b.Registration == Id(9999)));
            Assert.Equal(500, h.Service.Snapshot.Bindings.Length);
            Assert.DoesNotContain(h.Service.Snapshot.Bindings, b => b.Registration == Id(stale ? 1200 : 1000));
            if (stale) Assert.Contains(h.Service.Snapshot.Bindings, b => b.Registration == Id(1000));
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task RejectedAdmissionAtCapacityPreservesEveryDurableApproval()
    {
        using var temp = new TempDirectory(); var clock = new Clock(); string setup = Identity.Hash("fixture");
        using (var j = new Journal(temp.Path))
        {
            for (int i = 0; i < 500; i++) j.State.Apply(new Change { Kind = "binding", Binding = new(Id(1000 + i), "p" + i, UserHash, setup, i, i + 1) });
            j.Compact();
        }
        var roster = Enumerable.Range(1000, 500).Select(Id).ToArray();
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" },
            send: (request, _) => {
                if (request.RequestUri!.Segments[^1] != "bindings") return Task.FromResult(ApprovalResponse(request));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new {
                    currentRegistrations = RosterKeys(request, roster), accepted = Array.Empty<string>() })) });
            });
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Service.Snapshot.Bindings.Length == 500);
            var bind = h.Service.Bind(Id(9999), "candidate", UserHash, default);
            await Pump(clock, () => bind.IsCompleted); Assert.False(await bind);
            Assert.Equal(roster.Order(), h.Service.Snapshot.Bindings.Select(b => b.Registration).Order());
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Theory] [InlineData(false, false)] [InlineData(true, false)] [InlineData(false, true)]
    public async Task RejectedRegistrationCannotBlockCurrentProfilesSummaryAfterRestart(bool rotated, bool currentMismatch)
    {
        using var temp = new TempDirectory(); var clock = new Clock(); long now = clock.GetUtcNow().ToUnixTimeSeconds();
        string setup = Identity.Hash("fixture"); Seed(temp.Path, now, binding: true);
        using (var j = OpenAfterStop(temp.Path))
        {
            j.Commit(new Change { Kind = "binding", Binding = new(Id(1000), "profile", UserHash, setup, now, j.State.Seq + 1) });
            var e = new Engine(j, new Model(), Identity.ServerKey("fixture")); var recovery = e.BeginRecovery(setup, now - 301);
            j.Commit(new Change { Kind = "recovery", Recovery = recovery with { Complete = true, Emitted = true, HasAddition = true } },
                new() { Kind = "recoveryItem", RecoveryItem = new(Id(1), recovery.Id, setup) });
            e.Put(new Notice { EventId = Id(100), Op = "summary", Stage = "outbox", SetupHash = setup, QueuedAt = now - 300, FirstSeenAt = now - 300, At = now,
                OutageStart = now - 301, OutageId = recovery.Id, Profile = "profile", PresentationKey = Identity.PresentationKey(Identity.ServerKey("fixture"), "profile") });
        }
        var fake = new CompatFake { Libraries = [FixtureLibrary(now)] }; fake.Add(1);
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = rotated ? "rotated" : "fixture",
                RetiredSecrets = rotated ? [new() { Secret = "fixture", RetiredAt = now }] : [] }, compat: fake,
            send: (request, _) => {
                if (request.RequestUri!.Segments[^1] != "bindings") return Task.FromResult(ApprovalResponse(request));
                using var json = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                var accepted = json.RootElement.GetProperty("bindings").EnumerateArray().Select(b => b.GetProperty("registration").GetString()).Where(id => id == Id(999)).ToArray();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { currentRegistrations = RosterKeys(request, currentMismatch ? [Id(999), Id(1000)] : [Id(999)]), accepted })) });
            });
        await h.Service.StartAsync(default);
        try { await Pump(clock, () => SentEvents(h).Any()); Assert.Equal("summary", Assert.Single(SentEvents(h)).GetProperty("op").GetString()); }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact] public async Task RecoveryAdditionSurvivesACompleteCensusWhileApprovalIsPending()
    {
        using var temp = new TempDirectory(); using var j = new Journal(temp.Path);
        var fake = new CompatFake(); fake.Add(1); Bound(j);
        using var lanes = new LibraryLanes(fake, "key", new Clock());
        var engine = new Engine(j, lanes, "key"); var recovery = engine.BeginRecovery(Setup, 1000);
        j.Commit(new Change { Kind = "recovery", Recovery = recovery with { HasAddition = true } },
            new() { Kind = "recoveryItem", RecoveryItem = new(Id(1), recovery.Id, Setup) });
        engine.AdvanceRecovery(Setup, 1001, true, waitForApproval: true);
        Assert.True(j.State.Recoveries[Setup].Complete); Assert.False(j.State.Recoveries[Setup].Emitted);
        Assert.Equal(recovery.Id, engine.BeginRecovery(Setup, 1002).Id);
        Assert.Contains(j.State.RecoveryItems.Values, item => item.Id == Id(1) && item.OutageId == recovery.Id);
        engine.AdvanceRecovery(Setup, 1003, false);
        Assert.Equal(new[] { UserHash }, (await engine.Submit(lanes, Assert.Single(j.State.Notices.Values), 1003))!.Audience);
    }

    [Theory] [InlineData(1, false)] [InlineData(1, true)] [InlineData(9, false)]
    public async Task CandidatePresentAtRecoveryCompletionIsIncludedBeforeEmission(int queuedProfiles, bool slowReports)
    {
        using var temp = new TempDirectory(); var clock = new Clock(); long now = clock.GetUtcNow().ToUnixTimeSeconds();
        string setup = Identity.Hash("fixture"); Seed(temp.Path, now, binding: true);
        using (var j = OpenAfterStop(temp.Path))
        {
            var engine = new Engine(j, new Model(), Identity.ServerKey("fixture"));
            var recovery = engine.BeginRecovery(setup, now - 601);
            j.Commit(new Change { Kind = "recovery", Recovery = recovery with { HasAddition = true } },
                new() { Kind = "recoveryItem", RecoveryItem = new(Id(1), recovery.Id, setup) });
        }
        bool entered = false; var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new CompatFake { Libraries = [FixtureLibrary(now)] }; fake.Add(1);
        ServiceHarness? running = null; var refreshes = new ConcurrentBag<Task<bool>>();
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" }, compat: fake,
            send: async (request, ct) => {
                if (request.RequestUri!.Segments[^1] == "bindings") {
                    entered = true; await release.Task.WaitAsync(ct);
                    if (slowReports) {
                        clock.Advance(TimeSpan.FromSeconds(3));
                        refreshes.Add(running!.Service.Bind(Id(999), "profile", UserHash, default));
                    }
                }
                return ApprovalResponse(request);
            });
        running = h;
        var binds = Enumerable.Range(0, queuedProfiles).Select(i => h.Service.Bind(Id(1000 + i), "profileB" + i, UserHash, default)).ToArray();
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => entered); Assert.All(binds, task => Assert.False(task.IsCompleted));
            Assert.DoesNotContain(SentEvents(h), e => e.GetProperty("op").GetString() == "summary");
            release.SetResult();
            // Keep CPU slices representative while the transport itself advances three seconds.
            for (int tick = 0; tick < 2000 && !(binds.All(task => task.IsCompleted) && SentEvents(h).Count(e => e.GetProperty("op").GetString() == "summary") == queuedProfiles + 1); tick++)
            { clock.Advance(TimeSpan.FromMilliseconds(50)); await Task.Delay(5); }
            Assert.Equal(queuedProfiles + 1, SentEvents(h).Count(e => e.GetProperty("op").GetString() == "summary"));
            Assert.All(await Task.WhenAll(binds), approved => Assert.True(approved));
            Assert.Equal(Enumerable.Range(0, queuedProfiles).Select(i => "profileB" + i).Prepend("profile").Order(), SentEvents(h).Where(e => e.GetProperty("op").GetString() == "summary").Select(e => e.GetProperty("profile").GetString()).Order());
        }
        finally {
            release.TrySetResult(); await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30));
            await Task.WhenAll(refreshes).WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    [Fact] public async Task RejectedRefreshStopsReportingUntilAnotherExplicitBind()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds(), binding: true);
        bool reject = false;
        using var h = new ServiceHarness(temp.Path, clock, new PluginConfiguration { Enabled = true, Secret = "fixture" },
            send: (request, _) => Task.FromResult(request.RequestUri!.Segments[^1] == "bindings" && reject
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new {
                    currentRegistrations = RosterKeys(request, [Id(999)]), accepted = Array.Empty<string>() })) }
                : ApprovalResponse(request)));
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Posts.Any(p => p.Route == "bindings"));
            reject = true;
            var bind = h.Service.Bind(Id(999), "profile", UserHash, default);
            await Pump(clock, () => bind.IsCompleted); Assert.False(await bind);
            int reports = h.Posts.Count(p => p.Route == "bindings");
            for (int i = 0; i < 20; i++) { clock.Advance(TimeSpan.FromSeconds(3)); await Task.Delay(5); }
            Assert.Equal(reports, h.Posts.Count(p => p.Route == "bindings"));
            reject = false;
            var retry = h.Service.Bind(Id(999), "profile", UserHash, default);
            await Pump(clock, () => retry.IsCompleted); Assert.True(await retry);
        }
        finally { await h.Service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    private static string[] RosterKeys(HttpRequestMessage request, IEnumerable<string> registrations) =>
        registrations.Select(id => Identity.RegistrationRosterKey(Identity.Hash(request.Headers.Authorization!.Parameter!), id)).ToArray();

    private static HttpResponseMessage ApprovalResponse(HttpRequestMessage request)
    {
        using var json = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
        var root = json.RootElement;
        request.Options.TryGetValue(new HttpRequestOptionsKey<string[]>("fixture-roster"), out var roster);
        string body = root.TryGetProperty("bindings", out var bindings) && request.RequestUri!.Segments[^1] == "bindings"
            ? JsonSerializer.Serialize(new { currentRegistrations = RosterKeys(request, roster ?? bindings.EnumerateArray().Select(b => b.GetProperty("registration").GetString()!).ToArray()),
                accepted = bindings.EnumerateArray().Select(b => b.GetProperty("registration").GetString()).ToArray() })
            : root.TryGetProperty("events", out var events)
                ? JsonSerializer.Serialize(new { accepted = events.EnumerateArray().Select(e => e.GetProperty("e").GetString()).ToArray() }) : "{}";
        return new(HttpStatusCode.OK) { Content = new StringContent(body) };
    }

    private static NotificationsController Controller(NotificationService service, Guid? user)
    {
        var result = new NotificationsController(service, Proxy<IServerApplicationHost>((_, _) => "fixture"));
        result.ControllerContext = new() { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(user is null ? new ClaimsIdentity() : new ClaimsIdentity([new Claim("Jellyfin-UserId", user.Value.ToString("N"))], "Jellyfin")) } }; return result;
    }
    // Real-time limits only bound a hang. GitHub's Intel Mac can take tens of
    // times longer than a developer machine for the same step.
    internal static async Task Until(Func<bool> predicate)
    {
        var until = DateTime.UtcNow.AddSeconds(60);
        while (!predicate()) { if (DateTime.UtcNow > until) throw new TimeoutException("Fixture did not progress"); await Task.Delay(5); }
    }
    internal static async Task Poll(Action action) => await Until(() => { try { action(); return true; } catch (LibraryPendingException) { return false; } });
    // Stopping never waits for the storage thread, so its files can still be open
    // for a moment. The service retries; a test that reads them has to do the same.
    internal static Journal OpenAfterStop(string path)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try { return new Journal(path, Path.GetDirectoryName(path)!, default, TimeSpan.FromSeconds(10), versioned: true); }
            catch (IOException) when (DateTime.UtcNow < until) { Thread.Sleep(20); }
        }
    }
    // The library lanes work in real time. Tests that count on when a later
    // heartbeat falls use a small step, so a busy machine adds little virtual time.
    internal static async Task Pump(Clock clock, Func<bool> predicate, double step = 1)
    {
        // Only bounds a real hang. Hundreds of reads at about ten milliseconds a
        // step already take four seconds on a fast machine.
        var until = DateTime.UtcNow.AddSeconds(60);
        while (!predicate()) { if (DateTime.UtcNow > until) throw new TimeoutException("Fixture did not progress"); clock.Advance(TimeSpan.FromSeconds(step)); await Task.Delay(5); }
    }
    internal sealed class Clock : TimeProvider
    {
        // A heartbeat and an iteration have both reached their sleep points.
        internal bool Sleeping
        {
            get { lock (timers) return timers.Count(t => t.Due > ticks && t.Due <= ticks + TimeSpan.TicksPerSecond) == 2; }
        }
        private long ticks;
        private long wall = DateTimeOffset.Parse("2026-11-03T12:00:00Z").Ticks;
        private readonly List<Timer> timers = [];
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref wall), TimeSpan.Zero);
        internal void Jump(TimeSpan delta) => Interlocked.Add(ref wall, delta.Ticks);
        internal void Advance(TimeSpan duration)
        {
            Interlocked.Add(ref ticks, duration.Ticks); Interlocked.Add(ref wall, duration.Ticks);
            Timer[] due;
            lock (timers) due = timers.Where(t => t.Due <= ticks && !t.Disposed).ToArray();
            foreach (var t in due) { t.Due = long.MaxValue; t.Callback(t.State); }
        }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        { var timer = new Timer(callback, state, timers) { Due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : GetTimestamp() + dueTime.Ticks }; lock (timers) timers.Add(timer); return timer; }
        private sealed class Timer(TimerCallback callback, object? state, List<Timer> timers) : ITimer
        {
            internal long Due; internal bool Disposed; internal readonly TimerCallback Callback = callback; internal readonly object? State = state;
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;
            public void Dispose() { lock (timers) { Disposed = true; timers.Remove(this); } }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
    internal sealed class CompatFake : IJellyfinCompat
    {
        internal readonly ConcurrentDictionary<string, BaseItem> Items = [];
        internal Library[] Libraries = [];
        internal volatile string? Failure;
        internal WeakReference<string>? FailedId;
        internal bool FailInventory;
        internal int Polls;
        internal readonly ConcurrentQueue<string> Queries = new();
        internal string? Digest;
        internal string[] DescribeFolders = [Id(8)];
        internal IReadOnlyList<Guid>? CensusIds;
        internal Func<string, Guid[]>? Membership;
        internal string? BlockedLibrary;
        internal volatile string? FailingLibrary;
        internal LibraryRoot[]? Roots;
        internal JellyfinCompat? InventorySource;
        internal DateTime? Shortcut = DateTime.UnixEpoch;
        internal string? BlockOp, BlockedId; internal ManualResetEventSlim? Block; internal int Entered, ThreadId, Returned;
        private void Wait(string op) { if (BlockOp != op) return; Interlocked.Increment(ref Entered); ThreadId = Environment.CurrentManagedThreadId; Block!.Wait(); }
        internal void Add(int id) => Items[Id(id)] = new Movie { Id = Guid.ParseExact(Id(id), "N"), Path = Path.Combine(Path.GetTempPath(), "jellysee-fixture-library", id + ".mkv") };
        internal Action<string>? OnGet;
        public BaseItem? Get(string id) { OnGet?.Invoke(id); CheckLookup("metadata", id); var item = Items.GetValueOrDefault(id); if (BlockedId == id && BlockOp == "get") { Wait("get"); Interlocked.Increment(ref Returned); } return item; }
        public string? TitleType(BaseItem item) => item is Movie ? "Movie" : item is MediaBrowser.Controller.Entities.TV.Series ? "Series" : null;
        public bool IsTitle(BaseItem item) => TitleType(item) != null;
        public Title Describe(BaseItem item, long seq, int life) { Wait("describe"); return new(item.Id.ToString("N"), "Movie", DescribeFolders, Digest, seq, life); }
        internal string[] AdminHashes = [UserHash];
        internal Func<string, string[]>? AdminLookup;
        public string[] AdminUserHashes(string serverKey) { Wait("admins"); return AdminLookup?.Invoke(serverKey) ?? AdminHashes; }
        internal bool ReadyValue = true;
        internal readonly ConcurrentBag<string> Reads = [];
        public bool Ready(BaseItem item, long queuedAt, long now) { Reads.Add(item.Id.ToString("N")); return ReadyValue; }
        public string? Series(BaseItem item) => null;
        internal bool CancelLookup;
        internal int LookupFailures;
        private void CheckLookup(string kind, string? id)
        {
            if (Failure != kind || kind != "roster" && id != Id(2) && id != Id(6)) return;
            if (kind == "metadata") FailedId = new(id!);
            Interlocked.Increment(ref LookupFailures);
            if (CancelLookup) throw new OperationCanceledException();
            if (kind == "roster") throw new MissingMethodException();
            throw new IOException();
        }
        public string[] Users(string serverKey)
        {
            if (Failure == "timeout") throw new LibraryCallException();
            CheckLookup("roster", null);
            return Failure == "duplicate" ? [UserHash, UserHash] : UserTable;
        }
        internal string[] UserTable = [UserHash];
        internal string[] AllowedHashes = [UserHash];
        internal bool AudienceAllowed = true;
        internal int AudienceCalls;
        public string[] Audience(BaseItem? item, string[] folders, string serverKey)
        {
            if (item is null && Failure == "folders") throw new IOException();
            CheckLookup("audience", item?.Id.ToString("N"));
            Interlocked.Increment(ref AudienceCalls);
            return AudienceAllowed ? AllowedHashes : [];
        }
        public Library[] Inventory()
        {
            Interlocked.Increment(ref Polls);
            if (FailInventory && CancelLookup) throw new OperationCanceledException();
            return FailInventory ? throw new IOException("private-library-path") : Libraries;
        }
        public InventoryView ReadInventory()
        {
            if (InventorySource != null) return InventorySource.ReadInventory();
            var libraries = Inventory();
            var view = new InventoryView(libraries, Roots ?? [new(Id(8), Path.Combine(Path.GetTempPath(), "jellysee-fixture-library"))])
            {
                NewestShortcutUtc = Shortcut is { } written ? libraries.ToDictionary(l => l.DirectoryKey, _ => written) : []
            };
            Wait("inventory");
            return view;
        }
        public IReadOnlyList<Guid> Ids(string libraryId) { Queries.Enqueue(libraryId); if (libraryId == FailingLibrary) throw new IOException(); if (BlockedLibrary is null || BlockedLibrary == libraryId) Wait("ids"); return InventorySource?.Ids(libraryId) ?? Membership?.Invoke(libraryId) ?? CensusIds ?? Items.Values.Select(i => i.Id).ToArray(); }
    }
    private sealed class RecordingLog : ILogger<NotificationService>
    {
        internal readonly List<string> Messages = [];
        internal bool ThrowAfterRecording;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { Assert.Null(exception); Messages.Add(formatter(state, exception)); if (ThrowAfterRecording) throw new IOException("private-log-path"); }
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct); }
    private sealed class ServiceHarness : IDisposable
    {
        // For long comparisons, advance only between iterations and after all
        // already dispatched reads finish. Real worker speed cannot age a call.
        [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "lanes")]
        private static extern ref LibraryLanes Lanes(NotificationService service);
        internal async Task Step(Clock clock, TimeSpan step)
        {
            await Until(() => clock.Sleeping);
            var lanes = Lanes(Service);
            await Task.WhenAll(lanes.Census.CallAsync(() => true, default), lanes.Live.CallAsync(() => true, default))
                .WaitAsync(TimeSpan.FromSeconds(60));
            clock.Advance(step);
        }
        internal async Task StepUntil(Clock clock, Func<bool> predicate)
        {
            for (int i = 0; !predicate(); i++)
            {
                Assert.True(i < 2000, "Fixture did not progress in 2000 iterations");
                await Step(clock, TimeSpan.FromSeconds(1));
            }
        }
        private readonly Dispatch taskManager;
        internal readonly NotificationService Service;
        internal readonly PluginConfiguration Config;
        internal readonly CompatFake Compat;
        internal EventHandler<ItemChangeEventArgs>? Added;
        internal EventHandler<ItemChangeEventArgs>? Updated;
        internal EventHandler<ItemChangeEventArgs>? Removed;
        internal void EmitRemove(BaseItem item) => Removed?.Invoke(this, new() { Item = item });
        internal void EmitAdd(int id) => Added?.Invoke(this, new() { Item = Compat.Items[Id(id)] });
        internal void EmitUpdate(int id) => Updated?.Invoke(this, new() { Item = Compat.Items[Id(id)] });
        internal readonly RelayClient Relay;
        internal readonly ConcurrentQueue<(string Route, string Body)> Posts = new();
        internal ServiceHarness(string path, Clock clock, PluginConfiguration config, Func<(string Directory, string Root)>? paths = null,
            Func<TimeSpan, CancellationToken, Task>? retry = null, RecordingLog? logger = null,
            Func<string, string, CancellationToken, StateOwnership, Journal>? factory = null, CompatFake? compat = null,
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? send = null, ITaskManager? tasks = null, IJellyfinCompat? adapter = null, Plugin? plugin = null)
        {
            Config = config; Compat = compat ?? new CompatFake();
            tasks ??= RefreshTasks(() => false, last: () => FinishedScan(clock));
            taskManager = (Dispatch)tasks;
            Relay = new RelayClient(new Handler(async (request, ct) =>
            {
                string body = await request.Content!.ReadAsStringAsync(ct); Posts.Enqueue((request.RequestUri!.Segments[^1], body));
                using var json = JsonDocument.Parse(body);
                var submitted = json.RootElement.TryGetProperty("bindings", out var bindings)
                    ? bindings.EnumerateArray().Select(b => b.GetProperty("registration").GetString()!).ToArray() : [];
                var roster = (Service?.Snapshot.Bindings.Select(b => b.Registration) ?? []).Concat(submitted).Distinct().Take(500).ToArray();
                request.Options.Set(new HttpRequestOptionsKey<string[]>("fixture-roster"), roster);
                if (send is not null) return await send(request, ct);
                return ApprovalResponse(request);
            }));
            Service = new NotificationService(Proxy<ILibraryManager>((method, args) =>
            {
                if (method.Name == "add_ItemAdded") Added += (EventHandler<ItemChangeEventArgs>)args![0]!;
                if (method.Name == "remove_ItemAdded") Added -= (EventHandler<ItemChangeEventArgs>)args![0]!;
                if (method.Name == "add_ItemRemoved") Removed += (EventHandler<ItemChangeEventArgs>)args![0]!;
                if (method.Name == "remove_ItemRemoved") Removed -= (EventHandler<ItemChangeEventArgs>)args![0]!;
                if (method.Name == "add_ItemUpdated") Updated += (EventHandler<ItemChangeEventArgs>)args![0]!;
                if (method.Name == "remove_ItemUpdated") Updated -= (EventHandler<ItemChangeEventArgs>)args![0]!;
                return null;
            }), adapter ?? Compat, Proxy<IServerApplicationHost>((_, _) => "fixture"), Relay, logger ?? new RecordingLog(),
                () => plugin?.Configuration ?? config, paths ?? (() => (path, Path.GetDirectoryName(path)!)), TimeSpan.FromSeconds(30), retry, clock, tasks, openJournal: factory);
        }
        public void Dispose()
        {
            Service.Dispose();
            Assert.True(Service.DiagnosticsStopped.Wait(TimeSpan.FromSeconds(30)));
            Relay.Dispose();
            // An adapter exception can be caught by the processing loop.
            Assert.Null(taskManager.ForbiddenCall);
        }
    }
    public class Dispatch : DispatchProxy
    {
        internal Func<MethodInfo, object?[]?, object?> Call = null!;
        internal string? ForbiddenCall;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (this is ITaskManager && targetMethod!.Name is not ("get_ScheduledTasks" or "add_TaskExecuting" or
                "remove_TaskExecuting" or "add_TaskCompleted" or "remove_TaskCompleted"))
            {
                ForbiddenCall = targetMethod.Name;
                throw new InvalidOperationException(ForbiddenCall);
            }
            return Call(targetMethod!, args);
        }
    }
    private static T Proxy<T>(Func<MethodInfo, object?[]?, object?> call) where T : class
    { var value = DispatchProxy.Create<T, Dispatch>(); ((Dispatch)(object)value).Call = call; return value; }
}
