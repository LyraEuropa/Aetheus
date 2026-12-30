// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// O-31 (option B of 2026-12-13): the dispatch side of a reboot-window hold (<see cref="PipelineRun.HeldUntilUtc"/>).
/// The stage planner asks it first: a held run dispatches nothing and keeps saying why. Nothing else wakes a held run but
/// the scheduler recovery pass, which re-drives every run with pending steps and nothing in flight each sweep: that pass is
/// the hold's polling, and the first one after the end of the window dispatches the first stage. D21-28: a hold stored for
/// an Aetheus-scheduled reboot (taken before that decision, up to hours ahead) is no longer honoured; that reboot holds
/// stages only while it happens (<see cref="Aetheus.Back.Components.Servers.IServerRebootProgressReader"/>).
/// </summary>
public interface IPipelineRunRebootHoldRepository
{
    /// <summary>The run's waiting reason while its hold lasts; null when it is not held (any more).</summary>
    /// <param name="loadedRun">The run the caller read earlier in the same pass, or null to read the hold here. The
    /// hold is set only when the run is created, before any stage is planned, and only a cancellation lifts it: a run
    /// read in the pass can at worst still show a hold a concurrent cancellation has just lifted, which keeps the run
    /// waiting until the next recovery sweep, never a dispatch inside a window.</param>
    Task<string?> FindActiveHoldAsync(int runId, PipelineRun? loadedRun, CancellationToken ct);
}

internal sealed class PipelineRunRebootHoldRepository(AppDbContext db, TimeProvider clock) : IPipelineRunRebootHoldRepository
{
    public async Task<string?> FindActiveHoldAsync(int runId, PipelineRun? loadedRun, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (loadedRun is not null)
            return loadedRun.HeldUntilUtc is { } until && until > now && !PipelineRebootWindowHold.IsAetheusScheduledHold(loadedRun.WaitingReason)
                ? Describe(until, loadedRun.WaitingReason) : null;

        var held = await db.PipelineRuns.AsNoTracking()
            .Where(run => run.Id == runId && run.HeldUntilUtc != null && run.HeldUntilUtc > now)
            .Select(run => new { run.HeldUntilUtc, run.WaitingReason })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return held?.HeldUntilUtc is { } heldUntil && !PipelineRebootWindowHold.IsAetheusScheduledHold(held.WaitingReason)
            ? Describe(heldUntil, held.WaitingReason) : null;
    }

    private static string Describe(DateTime heldUntilUtc, string? waitingReason) =>
        waitingReason is { } reason && reason.Contains(PipelineRebootWindowHold.WaitMarker, StringComparison.Ordinal)
            ? reason
            : string.Create(CultureInfo.InvariantCulture,
                $"Held until {heldUntilUtc:yyyy-MM-dd HH:mm} UTC: a reboot window of a server it needs. {PipelineRebootWindowHold.WaitMarker}");
}
