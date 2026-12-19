// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Logs;
using Aetheus.Back.Components.Pipelines.Events;
using Aetheus.Back.Services.DomainEvents;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// O-20: the project logs page reads again when a run of the project ends. The lines the back writes itself at the
/// end of a task (failure reason, refused dispatch) do not go through the Logs module's live pushes, so the live line pushes
/// alone would leave them out until a reload. <c>PipelineRunCompleted</c> goes to the pipeline groups without the
/// project, hence this push on the scoped Project feed. It lives here, above Logs, since the run event is this module's.
/// </summary>
internal sealed class ProjectLogsRunCompletedPush(ILogRepository repo, IEntityChangeNotifier changes)
    : IDomainEventHandler<PipelineRunCompletedEvent>
{
    public async Task HandleAsync(PipelineRunCompletedEvent domainEvent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        // The organization scopes the push to the project's readers. The completion path that loaded the run with its
        // pipeline and project hands both over (no read on the task-completion budget, R10); a run of no project needs
        // nothing; any other raiser leaves the scope out and the project is read with its organization in one query.
        var scope = domainEvent.Scope;
        if (scope is { ProjectId: null }) return;
        var project = scope is { ProjectId: { } projectId, ProjectOrganizationId: { } organizationId }
            ? new RunProject(projectId, organizationId)
            : await repo.GetRunProjectAsync(domainEvent.PipelineRunId, ct).ConfigureAwait(false);
        if (project is null) return;
        await changes.BroadcastOperationalAsync(ResourceType.Project, project.ProjectId,
            OperationalRealtimeEvents.ProjectLogsChanged, ct, project.OrganizationId).ConfigureAwait(false);
    }
}
