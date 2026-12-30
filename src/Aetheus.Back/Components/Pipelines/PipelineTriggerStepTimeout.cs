// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Applies a <c>type: trigger</c> step's own <c>timeout_seconds</c> to its wait on the child run. A trigger step has no
/// agent task, so neither the agent nor <see cref="TaskTimeoutService"/> ever bounded it: nightly 3935's « Build and
/// test » (timeout_seconds 9000) waited 15 713 s and its run still ended Success. Past the timeout the step ends
/// <see cref="TaskExecutionStatus.Timeout"/> (a failure, continue_on_error applying as for any step), the child run
/// is cancelled like any run whose result nobody waits for, and the parent's stage advances.
/// <para>
/// Only a timeout the step writes is applied, 300 included: the parser keeps an absent <c>timeout_seconds</c> null
/// (<see cref="PipelineStepDefinition.TimeoutSeconds"/>). A step without one does not take the agent-task default
/// (<see cref="PipelineStepDefinition.DefaultTimeoutSeconds"/>, 300 s), which would end every trigger whose child
/// runs longer than five minutes; it keeps the hard backstop of
/// <see cref="BackgroundServicesOptions.TriggerStepStuckTimeout"/> alone, as before.
/// </para>
/// <para>
/// The timeout bounds the child's work, not its wait for a place: a server runs a bounded number of runs at a time
/// (D21-27), and a candidate queued behind a nightly must not expire without having run. It counts from the first step
/// handed to the child and leaves out what its steps waited since for a server busy with something else
/// (<see cref="TriggeredChildWait"/>), <c>longestPlaceWait</c> of wait at most in all
/// (<see cref="TriggeredChildStart.CountFrom"/>). The time a queued step waits for an agent that no longer polls counts.
/// </para>
/// One instance per reconciliation sweep: it caches each parent run's definition for that sweep.
/// </summary>
internal sealed class PipelineTriggerStepTimeout(
    IPipelineRepository repo,
    IPipelineRunDefinitionParser definitions,
    IPipelineRunService runService,
    ILogger logger,
    TimeSpan longestPlaceWait)
{
    private readonly Dictionary<int, PipelineYamlDefinition?> _definitions = [];

    /// <summary>The step's written <c>timeout_seconds</c> when the step has waited longer than it on the child's work, else null.</summary>
    internal async Task<int?> ExceededTimeoutSecondsAsync(PipelineStepRun step, int childRunId, DateTime now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (step.StartedAt is not { } startedAt)
            return null;
        var timeoutSeconds = DeclaredTimeoutSeconds(await DefinitionAsync(step.PipelineRunId, ct).ConfigureAwait(false), step);
        return timeoutSeconds is { } seconds
            && now - startedAt > TimeSpan.FromSeconds(seconds)
            && now - await CountFromAsync(startedAt, childRunId, now, ct).ConfigureAwait(false) > TimeSpan.FromSeconds(seconds)
                ? seconds
                : null;
    }

    /// <summary>The instant the step's timeouts count from.</summary>
    internal async Task<DateTime> CountFromAsync(DateTime waitStartedAt, int childRunId, DateTime now, CancellationToken ct) =>
        TriggeredChildStart.CountFrom(
            await repo.GetTriggeredChildStartAsync(childRunId, now, ct).ConfigureAwait(false), waitStartedAt, now, longestPlaceWait);

    /// <summary>Ends the step as Timeout (only while it is still Running), cancels its child run and advances the parent's
    /// stage. False when the step had already left Running (its child completed in between): nothing is done. When the
    /// cancellation or the advance throws, the step goes back to Running before the exception propagates, so the next
    /// sweep applies the timeout again instead of leaving the child running behind a step that no sweep reads.</summary>
    internal async Task<bool> TimeOutAsync(PipelineStepRun step, int timeoutSeconds, int childRunId, DateTime now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(step);
        var childNumber = (await repo.GetRunNumbersAsync([childRunId], ct).ConfigureAwait(false)).GetValueOrDefault(childRunId);
        var countedFrom = await CountFromAsync(step.StartedAt!.Value, childRunId, now, ct).ConfigureAwait(false);
        var waited = (int)(now - countedFrom).TotalSeconds;
        var queued = (int)(countedFrom - step.StartedAt.Value).TotalSeconds;
        var place = queued > 0
            ? string.Create(CultureInfo.InvariantCulture, $" (its {queued} s of wait for a place on a server not counted)")
            : string.Empty;
        var reason = string.Create(
            CultureInfo.InvariantCulture,
            $"the trigger step exceeded its timeout_seconds ({timeoutSeconds} s) after waiting {waited} s on child run #{childNumber}{place}, which was cancelled.");
        // The same atomic Running-to-terminal transition as a child's completion: whichever comes first wins.
        if (!await repo.TryResolveTriggeredStepAsync(step.Id, TaskExecutionStatus.Timeout, -1, null, null, reason, now, ct)
                .ConfigureAwait(false))
            return false;

        logger.LogWarning(
            "Trigger step {StepId} ({StepName}) of run {ParentRun} timed out after {Waited}s (timeout_seconds {Timeout}); cancelling child run {ChildRun}",
            step.Id, step.StepName, step.PipelineRunId, waited, timeoutSeconds, childRunId);
        try
        {
            var parentNumber = (await repo.GetRunNumbersAsync([step.PipelineRunId], ct).ConfigureAwait(false))
                .GetValueOrDefault(step.PipelineRunId);
            await runService.CancelRunAsync(
                childRunId,
                PipelineRunCancellation.BySystem(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Trigger step '{step.StepName}' of run #{parentNumber} exceeded its timeout of {timeoutSeconds} s")),
                ct).ConfigureAwait(false);
            await runService.AdvanceStageAsync(step.PipelineRunId, step.StageName, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Compensation, mandatory: a Timeout step is never swept again, so a step left Timeout on a failed
            // cancellation would leave its child running for good. Given back to Running, the next sweep times it out
            // again. Not bound to ct: a shutdown in the middle must not leave the step half applied either.
            await repo.TryReopenTimedOutTriggerStepAsync(step.Id, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        return true;
    }

    private async Task<PipelineYamlDefinition?> DefinitionAsync(int runId, CancellationToken ct)
    {
        if (_definitions.TryGetValue(runId, out var cached))
            return cached;
        var run = await repo.GetPipelineRunWithPipelineAsync(runId, ct).ConfigureAwait(false);
        var definition = run?.Pipeline is null ? null : definitions.Parse(run);
        _definitions[runId] = definition;
        return definition;
    }

    // The step definition the dispatcher used (PipelineStepTaskDispatcher: the stage by name, the step by its name
    // without the matrix leg suffix), and its timeout only when the step writes one.
    private static int? DeclaredTimeoutSeconds(PipelineYamlDefinition? definition, PipelineStepRun step)
    {
        var stage = definition?.Stages.FirstOrDefault(candidate => candidate.Name == step.StageName);
        var baseStepName = step.MatrixLeg is not null
            ? step.StepName.Replace($" [{step.MatrixLeg}]", string.Empty, StringComparison.Ordinal)
            : step.StepName;
        var timeout = stage?.Steps.FirstOrDefault(candidate => candidate.Name == baseStepName)?.TimeoutSeconds;
        return timeout is > 0 ? timeout : null;
    }
}
