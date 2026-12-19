// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines.Events;
using Aetheus.Back.Services.DomainEvents;

namespace Aetheus.Back.Components.Analysis.DependencyUpdates;

/// <summary>
/// O-23: hands a completed run to <see cref="NuGetAuditTrigger"/> on the background queue. The completion event is dispatched inline, inside
/// the task completion, and the trigger reads the run, its project's pipelines and its log: done inline, those reads would weigh on every
/// task completion of every project. Queued, they run in their own scope once the completion is over, and the completion sends no SQL
/// command for them. A run with no project is not queued, unless packages wait for the next feed pass (any completed run requests it).
/// </summary>
internal sealed class NuGetAuditTriggerHandler(IBackgroundTaskQueue queue, NuGetAuditTriggerMemory memory)
    : IDomainEventHandler<PipelineRunCompletedEvent>
{
    public Task HandleAsync(PipelineRunCompletedEvent domainEvent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        if (domainEvent.Scope is { ProjectId: null } && !memory.HasDeferred) return Task.CompletedTask;

        queue.Enqueue((services, token) => services.GetRequiredService<NuGetAuditTrigger>().ProcessAsync(domainEvent, token));
        return Task.CompletedTask;
    }
}
