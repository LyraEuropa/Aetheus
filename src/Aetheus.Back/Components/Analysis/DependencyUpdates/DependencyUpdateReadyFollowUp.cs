// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines.Events;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services.DomainEvents;
using Aetheus.Shared.Components.DependencyUpdates;

namespace Aetheus.Back.Components.Analysis.DependencyUpdates;

/// <summary>
/// R-30, decision of 2026-12-09: what follows the runs of an update's branch. When its CI and QA both succeeded, on an internal
/// repository <see cref="DependencyUpdateAutoMerge"/> merges a patch or minor update into the integration branch and launches the
/// project's candidate there (a major one gets its pull request for the user's review); on a repository that mirrors an external host
/// nothing is sent there (no external API call, no push): the update records that the request has to be opened on the origin, and the
/// subscribers are told. When its CI or its QA ends otherwise, the update needs attention and the subscribers are told once; it is not
/// abandoned. The step after a green CI and QA is done once per update (<see cref="DependencyUpdate.ReadyHandledAt"/>), whichever of the
/// completion event and the sweep of the next pass arrives first and however many times a run completes; until then each pass tries
/// again what stopped it.
/// </summary>
internal sealed class DependencyUpdateReadyFollowUp(
    DependencyUpdateRepository repository,
    IDependencyUpdateMergeRequests mergeRequests,
    DependencyUpdateAutoMerge autoMerge,
    DependencyUpdateNotices notices,
    TimeProvider timeProvider,
    ILogger<DependencyUpdateReadyFollowUp> logger) : IDomainEventHandler<PipelineRunCompletedEvent>
{
    private const int MaxReasonLength = 2048;

    /// <summary>Longer than the time between two passes (at least daily), so a lost event is still caught by the next sweep.</summary>
    private static readonly TimeSpan LostEventGrace = TimeSpan.FromDays(3);

    public async Task HandleAsync(PipelineRunCompletedEvent domainEvent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        if (await repository.FindOfQaRunAsync(domainEvent.PipelineRunId, ct).ConfigureAwait(false) is { } update)
        {
            if (update.ReadyHandledAt is not null) return;
            if (domainEvent.Outcome != PipelineStatus.Success)
            {
                if (domainEvent.Outcome.IsTerminal())
                    await autoMerge.RunNotGreenAsync(update, "QA", domainEvent.PipelineRunId, domainEvent.Outcome, false, ct).ConfigureAwait(false);
                return;
            }

            var ciStatus = update.CiPipelineRunId is { } ciRun
                ? (await repository.GetRunStatusesAsync([ciRun], ct).ConfigureAwait(false)).GetValueOrDefault(ciRun)
                : (PipelineStatus?)null;
            if (ciStatus != PipelineStatus.Success) return;
            await HandleReadyAsync(update, ct).ConfigureAwait(false);
            return;
        }

        // A red CI starts no QA (DependencyUpdateQaFollowUp): the update needs attention from here.
        if (domainEvent.Outcome != PipelineStatus.Success && domainEvent.Outcome.IsTerminal()
            && await repository.FindOfCiRunAsync(domainEvent.PipelineRunId, ct).ConfigureAwait(false) is { ReadyHandledAt: null } ciUpdate)
            await autoMerge.RunNotGreenAsync(ciUpdate, "CI", domainEvent.PipelineRunId, domainEvent.Outcome, false, ct).ConfigureAwait(false);
    }

    /// <summary>The sweep of each pass: an update whose completion event was lost (a restart, a handler that never ran) is handled here
    /// exactly as the event would have, once its runs are really over; one that needs attention is tried again.</summary>
    public async Task ResumeAsync(CancellationToken ct)
    {
        var waiting = await repository.GetAwaitingReadyAsync(ct).ConfigureAwait(false);
        if (waiting.Count == 0) return;
        var statuses = await repository.GetRunStatusesAsync(
            [.. waiting.SelectMany(update => new[] { update.CiPipelineRunId, update.QaPipelineRunId }).OfType<int>()], ct).ConfigureAwait(false);
        foreach (var update in waiting)
        {
            try
            {
                await ResumeOneAsync(update, StatusOf(statuses, update.CiPipelineRunId), StatusOf(statuses, update.QaPipelineRunId), ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Mandatory catch: one update that cannot be finished must not stop the others, nor the pass; it is found again next pass.
                repository.DiscardUnsavedChanges();
                logger.LogError(exception, "Dependency update {UpdateId}: the step after its runs failed; it is retried at the next pass", update.Id);
            }
        }
    }

    private async Task ResumeOneAsync(DependencyUpdate update, PipelineStatus? ci, PipelineStatus? qa, CancellationToken ct)
    {
        if (ci == PipelineStatus.Success && qa == PipelineStatus.Success)
            await HandleReadyAsync(update, ct).ConfigureAwait(false);
        else if (!Followed(update))
            return;
        else if (ci is { } ciStatus && ciStatus != PipelineStatus.Success && ciStatus.IsTerminal())
            await autoMerge.RunNotGreenAsync(update, "CI", update.CiPipelineRunId!.Value, ciStatus, true, ct).ConfigureAwait(false);
        else if (ci == PipelineStatus.Success && qa is { } qaStatus && qaStatus != PipelineStatus.Success && qaStatus.IsTerminal())
            await autoMerge.RunNotGreenAsync(update, "QA", update.QaPipelineRunId!.Value, qaStatus, true, ct).ConfigureAwait(false);
    }

    /// <summary>Whether the sweep follows a red update: one already marked as needing attention (told by its completion event), or one
    /// touched within <see cref="LostEventGrace"/> (its completion event may have been lost). An update red for longer, which no event ever
    /// marked (every red update from before the decision of 2026-12-09), is left as it is: no late notice, no CI run again.</summary>
    private bool Followed(DependencyUpdate update) =>
        update.Status == DependencyUpdateStatus.NeedsAttention || update.UpdatedAt >= timeProvider.GetUtcNow().UtcDateTime - LostEventGrace;

    private static PipelineStatus? StatusOf(IReadOnlyDictionary<int, PipelineStatus> statuses, int? runId) =>
        runId is { } id && statuses.TryGetValue(id, out var status) ? status : null;

    private async Task HandleReadyAsync(DependencyUpdate update, CancellationToken ct)
    {
        if (update.ReadyHandledAt is not null) return;
        var row = await mergeRequests.FindRepositoryAsync(update.GitInternalRepoId, update.ProjectId, ct).ConfigureAwait(false);
        if (row is null) return;
        if (!row.IsMirror)
        {
            await autoMerge.DeliverAsync(update, row.Repository, ct).ConfigureAwait(false);
            return;
        }

        await notices.ReadyAsync(update, DependencyUpdateReadyOutcome.PullRequestToOpenOnOrigin, DependencyUpdateLeftBehind.Of(update.Reason), ct)
            .ConfigureAwait(false);
        Note(update, $"CI and QA of {update.Branch} succeeded: the merge request has to be opened on the origin of this mirror repository (nothing was sent there).");
        update.ReadyHandledAt = timeProvider.GetUtcNow().UtcDateTime;
        update.UpdatedAt = update.ReadyHandledAt.Value;
        await repository.SaveAsync(ct).ConfigureAwait(false);
        logger.LogInformation("Dependency update {UpdateId}: CI and QA succeeded, {Outcome}", update.Id, DependencyUpdateReadyOutcome.PullRequestToOpenOnOrigin);
    }

    private static void Note(DependencyUpdate update, string note)
    {
        var said = DependencyUpdateLeftBehind.Without(update.Reason);
        var text = string.IsNullOrWhiteSpace(said) ? note : $"{said} {note}";
        update.Reason = DependencyUpdateLeftBehind.Keep(text, DependencyUpdateLeftBehind.Of(update.Reason), MaxReasonLength);
    }
}
