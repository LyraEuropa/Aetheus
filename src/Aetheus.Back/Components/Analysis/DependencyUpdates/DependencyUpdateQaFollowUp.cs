// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines.Events;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services.DomainEvents;

namespace Aetheus.Back.Components.Analysis.DependencyUpdates;

/// <summary>
/// PLAN-007: the QA of an automatic dependency update. The project's QA pipeline restores the artifacts of the CI run of the same commit
/// (its default <c>same-commit</c> selector), so it can only start once the CI run of the update has succeeded: launched earlier, it
/// would find nothing to test. Any other end of that CI run (failed, cancelled, partial, rejected) starts no QA and the reason is
/// written on the update (and <see cref="DependencyUpdateReadyFollowUp"/> marks it as needing attention). The QA is launched once per
/// CI run of the update, with the variables of the CI launch, and nothing else follows on the branch: no candidate, no release, no
/// deployment there. Once the CI and the QA both succeeded, <see cref="DependencyUpdateAutoMerge"/> merges a patch or minor update into the
/// integration branch and launches the candidate there (decision of 2026-12-09).
/// </summary>
internal sealed class DependencyUpdateQaFollowUp(
    DependencyUpdateRepository repository,
    IDependencyUpdatePipelines pipelines,
    TimeProvider timeProvider,
    ILogger<DependencyUpdateQaFollowUp> logger) : IDomainEventHandler<PipelineRunCompletedEvent>
{
    private const int MaxReasonLength = 2048;

    public async Task HandleAsync(PipelineRunCompletedEvent domainEvent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        if (await repository.FindOfCiRunAsync(domainEvent.PipelineRunId, ct).ConfigureAwait(false) is not { } update) return;
        if (update.QaPipelineId is not { } qaPipelineId || update.QaPipelineRunId is not null) return;

        if (domainEvent.Outcome != PipelineStatus.Success)
        {
            Note(update, $"QA not started: the CI run {domainEvent.PipelineRunId} ended as {domainEvent.Outcome}.");
            await repository.SaveAsync(ct).ConfigureAwait(false);
            return;
        }

        var launch = await pipelines.LaunchAsync(qaPipelineId, update.Branch!, update.CommitSha!, update.Id, ct).ConfigureAwait(false);
        update.QaPipelineRunId = launch.RunId;
        if (launch.Refusal is { } refusal) Note(update, $"QA not started: {refusal}");
        else update.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;
        await repository.SaveAsync(ct).ConfigureAwait(false);
        logger.LogInformation("Dependency update {UpdateId}: QA run {RunId} after CI run {CiRunId}", update.Id, launch.RunId, domainEvent.PipelineRunId);
    }

    private void Note(DependencyUpdate update, string note)
    {
        var said = DependencyUpdateLeftBehind.Without(update.Reason);
        var text = string.IsNullOrWhiteSpace(said) ? note : $"{said} {note}";
        update.Reason = DependencyUpdateLeftBehind.Keep(text, DependencyUpdateLeftBehind.Of(update.Reason), MaxReasonLength);
        update.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;
    }
}
