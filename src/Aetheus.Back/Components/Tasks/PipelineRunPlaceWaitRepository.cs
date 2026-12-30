// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Tasks;

/// <summary>
/// Says on each run why its queued step is not handed out (D21-27): the claim knows it, the scheduler does not, since the
/// step is dispatched and the agent healthy. A reason recorded by the scheduler, by the agent's memory wait or by the claim
/// of another server stays in place, and an unchanged sentence writes nothing, so "waiting since" measures the whole wait
/// and an idle poll writes nothing.
/// </summary>
internal sealed class PipelineRunPlaceWaitRepository(AppDbContext db)
{
    /// <param name="serverName">The server whose agent claims.</param>
    /// <param name="reasons">Every run with a step queued on the server: the reason it is held, or null when it is not.</param>
    /// <param name="now">When a wait that begins is said to have begun.</param>
    /// <param name="ct">Cancellation.</param>
    internal async Task RecordAsync(
        string serverName, IReadOnlyDictionary<int, string?> reasons, DateTime now, CancellationToken ct)
    {
        if (reasons.Count == 0) return;
        var runIds = reasons.Keys.ToList();
        var recorded = await db.PipelineRuns.AsNoTracking()
            .Where(run => runIds.Contains(run.Id))
            .Select(run => new { run.Id, run.WaitingReason })
            .ToListAsync(ct).ConfigureAwait(false);
        var changed = recorded
            .Where(run => (run.WaitingReason is null || PipelineRunPlaceWait.IsFor(run.WaitingReason, serverName))
                && !string.Equals(run.WaitingReason, reasons[run.Id], StringComparison.Ordinal))
            .Select(run => run.Id)
            .ToList();
        if (changed.Count == 0) return;

        foreach (var run in await db.PipelineRuns.Where(run => changed.Contains(run.Id)).ToListAsync(ct).ConfigureAwait(false))
        {
            run.WaitingReason = reasons[run.Id];
            run.WaitingSince = run.WaitingReason is null ? null : now;
        }
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
