using Jellyfin.Plugin.JellySeeNotifications.Core;
using Xunit;

namespace Jellyfin.Plugin.JellySeeNotifications.Tests;

internal static class EngineSteps
{
    internal static Task Advance(this Engine engine, long now, bool removals = false) =>
        ReliabilityTests.Until(() =>
        {
            engine.ResetPendingWork();
            if (removals) engine.AdvanceRemovals(now, Assert.Fail);
            else engine.AdvanceAdds(now, Assert.Fail);
            return !engine.WorkPending;
        });

    internal static async Task<Notice?> Submit(this Engine engine, LibraryLanes lanes, Notice original, long now)
    {
        if (engine.Prepare(original, now) is not { } notice) return null;
        Dictionary<string, Engine.Evidence> evidence = [];
        if (notice.Op == "summary")
            await ReliabilityTests.Poll(() => evidence[notice.OutageId!] = engine.SummaryEvidence(notice, now));
        LibraryLanes.Submission? batch = null;
        await ReliabilityTests.Poll(() => batch = lanes.Handoff(notice.SetupHash, [notice], evidence, now));
        return engine.ApplyDecision(Assert.Single(batch!.Decisions), batch.At, now);
    }
}
