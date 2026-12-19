// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// PLAN-003 (ats-ci 4852, 2026-12-11): what becomes of a System:Cleanup no runner could take when the run reached it.
/// The cleanup is housekeeping, injected with <c>continue_on_error</c>: it never decides a run whose own steps all
/// succeeded. Before, the planner read "no runner" as an unmatched stage and failed the run (and the candidate above
/// it) with <c>InfrastructureMismatch: no online pipeline runner is available</c>, even when the cleanup had in fact
/// been queued durably for the run's offline runner. Now its steps are skipped and the run carries a warning that says
/// which of the two happened; the run then ends with the status its own steps earned.
/// </summary>
internal static class PipelineUndispatchedCleanup
{
    /// <summary>Skips the cleanup steps and records why: <paramref name="refusal"/> when the runner holding the workspace
    /// refused it (deployment target or run isolation policy), else whether it was queued for that runner or had none.
    /// False when the run is no longer active (it already ended), so there is nothing left to settle.</summary>
    public static async Task<bool> SettleAsync(
        IPipelineRepository repo, IPipelineRunFinalizer finalizer, int runId, List<PipelineStepRun> cleanupSteps,
        string? refusal, CancellationToken ct)
    {
        if (!await finalizer.IsRunActiveAsync(runId, ct).ConfigureAwait(false)) return false;
        // A cleanup queued durably for the run's offline affinity runner has its steps marked failed by the factory.
        var queuedForItsRunner = cleanupSteps.Any(step => step.Status == TaskExecutionStatus.Failed);
        finalizer.MarkStepsAs(cleanupSteps, TaskExecutionStatus.Skipped);
        await repo.SaveChangesAsync(ct).ConfigureAwait(false);
        var warning = refusal is not null
            ? PipelineProblem.Of(
                PipelineProblemCodes.SystemCleanupRefused,
                $"System cleanup did not run: {refusal} The run is judged on its own steps; its workspace may remain on that runner.",
                ("reason", refusal))
            : queuedForItsRunner
            ? PipelineProblem.Of(
                PipelineProblemCodes.SystemCleanupAwaitsRunner,
                "System cleanup is queued for the original affinity runner; its workspace requires reconciliation when that runner returns online.")
            : PipelineProblem.Of(
                PipelineProblemCodes.SystemCleanupNoRunner,
                "System cleanup did not run: no online pipeline runner could take it. The run is judged on its own steps; its workspace may remain on the runner that held it.");
        await repo.AppendRunWarningsAsync(runId, [warning.ToStored()], ct).ConfigureAwait(false);
        return true;
    }
}
