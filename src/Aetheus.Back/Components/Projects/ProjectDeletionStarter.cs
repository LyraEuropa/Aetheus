// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Back.Components.Projects;

/// <summary>Recette R-74: accepts a confirmed project deletion at once and runs it in the background.</summary>
public interface IProjectDeletionStarter
{
    /// <summary>Marks the project « being deleted » and starts, off the request, the wait for the server tasks
    /// (<paramref name="serverTaskIds"/>, the deletion's discoveries and removals) and then
    /// <see cref="IProjectDeletionService.DeleteAsync"/>. False when the project does not exist;
    /// <see cref="ConflictException"/> while one of its runs has not ended, or when it is already being deleted
    /// (code <see cref="ProjectDeletionErrorCodes.InProgress"/>).</summary>
    Task<bool> StartAsync(int projectId, IReadOnlyCollection<int> serverTaskIds, string? requestedBy, CancellationToken ct = default);
}

/// <summary>
/// Recette R-74 (ADR-058): a deletion took 49 s in production (13 s of server removals, then one 36 s transaction)
/// while the dialog said nothing. The request now only marks the project (<c>Project.DeletionStartedAt</c>, seen by
/// every user and after a reload) and answers; the work runs here, in its own scope, with the guards and the name of the
/// user who confirmed. It waits for the server tasks (as the dialog did, <see cref="TaskWait"/> at most), then deletes
/// through <see cref="IProjectDeletionService.DeleteAsync"/>, unchanged: rows in one transaction only once the server
/// tasks prove everything removed, otherwise « Suppression à terminer » (R-51). Never a half deletion: a failure rolls
/// the transaction back, the project leaves the « being deleted » state with the reason
/// (<c>Project.DeletionFailure</c>), and the failure is logged, audited (<c>DeletionFailed</c>) and pushed to the
/// clients. A backend that stops mid-way is caught by <see cref="ProjectDeletionRecoveryWorker"/>.
/// </summary>
public sealed class ProjectDeletionStarter(
    IProjectDeletionRepository repo,
    IProjectServerCleanupGuardSource guards,
    ProjectDeletionTracker tracker,
    IServiceScopeFactory scopeFactory,
    IAuditService audit,
    IEntityChangeNotifier notifier,
    IHostApplicationLifetime lifetime,
    TimeProvider timeProvider,
    ILogger<ProjectDeletionStarter> logger) : IProjectDeletionStarter
{
    /// <summary>How long the server tasks are waited for, as the dialog did before: a task still running then is
    /// not proved, so the project waits for its cleanup (R-51).</summary>
    internal static readonly TimeSpan TaskWait = TimeSpan.FromMinutes(5);

    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    /// <summary>The longest a background deletion runs, waiting included; past it, it is stopped and fails. Well
    /// under <see cref="ProjectDeletionRecoveryWorker.StaleAfter"/>, so a running deletion is never taken as stale.</summary>
    internal static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(15);

    public async Task<bool> StartAsync(
        int projectId, IReadOnlyCollection<int> serverTaskIds, string? requestedBy, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(serverTaskIds);
        var scope = await repo.ResolveScopeAsync(projectId, ct).ConfigureAwait(false);
        if (scope is null) return false;
        var activeRuns = await repo.CountActiveRunsAsync(scope, ct).ConfigureAwait(false);
        if (activeRuns > 0)
            throw new ConflictException(string.Create(CultureInfo.InvariantCulture,
                $"Project '{scope.ProjectName}' has {activeRuns} pipeline run(s) in progress. Cancel them or wait for them to end, then delete the project."));

        // Read now: the background has no request, and acts with the rights its user had when confirming.
        var pinned = await guards.GetAsync(ct).ConfigureAwait(false);
        var startedAt = timeProvider.GetUtcNow().UtcDateTime;
        if (!await repo.TryStartDeletionAsync(projectId, startedAt, ct).ConfigureAwait(false))
            throw new ConflictException($"Project '{scope.ProjectName}' is already being deleted.", ProjectDeletionErrorCodes.InProgress);

        await audit.LogAsync("DeletionStarted", "Project", projectId, string.Create(CultureInfo.InvariantCulture,
            $"{scope.ProjectName}; runs in the background; server tasks: {serverTaskIds.Count}"), ct).ConfigureAwait(false);
        await notifier.BroadcastAsync(ResourceType.Project, projectId, EntityChangeOps.Updated, ct,
            organizationId: scope.OrganizationId).ConfigureAwait(false);

        var job = new Job(projectId, scope.ProjectName, scope.OrganizationId, [.. serverTaskIds.Distinct()], pinned, requestedBy, startedAt);
        tracker.Run(projectId, () => RunAsync(job));
        return true;
    }

    /// <summary>The work itself, never throwing: whatever happens is reported.</summary>
    private async Task RunAsync(Job job)
    {
        using var budget = new CancellationTokenSource(MaxDuration, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, lifetime.ApplicationStopping);
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var services = Prepare(scope.ServiceProvider, job);
            await WaitForServerTasksAsync(services.GetRequiredService<IProjectServerCleanupService>(), job, linked.Token).ConfigureAwait(false);
            var outcome = await services.GetRequiredService<IProjectDeletionService>()
                .DeleteAsync(job.ProjectId, job.ServerTaskIds, linked.Token).ConfigureAwait(false);
            // Deleted: the row went with its mark. Null: the project was gone already. PendingCleanup: R-51 marked it.
            if (outcome == ProjectDeletionOutcome.PendingCleanup)
                await EndAsync(job, failure: null).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested && !budget.IsCancellationRequested)
        {
            // The host is stopping (ApplicationStopping cancelled the deletion's token): not a failure. Nothing is
            // retried by this backend: the transaction never committed, so the project is kept as it was and leaves the
            // « being deleted » state with the reason, to be deleted again; a hard stop that never reaches this line is
            // ended by ProjectDeletionRecoveryWorker instead.
            logger.LogInformation("Background deletion of project {ProjectId} ({ProjectName}) interrupted by the backend shutdown; the project is kept and must be deleted again",
                job.ProjectId, job.ProjectName);
            await EndAsync(job, Describe(new OperationCanceledException(), timedOut: false, stopping: true)).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Mandatory: a background failure has no caller to reach; it is logged, kept on the project and pushed.
            logger.LogError(exception, "Background deletion of project {ProjectId} ({ProjectName}) failed; the project is kept",
                job.ProjectId, job.ProjectName);
            await EndAsync(job, Describe(exception, budget.IsCancellationRequested, lifetime.ApplicationStopping.IsCancellationRequested))
                .ConfigureAwait(false);
        }
    }

    /// <summary>Leaves the « being deleted » state, in a fresh scope (the deletion's own context may hold a failed
    /// transaction): back to normal with the reason, or to « Suppression à terminer » when <paramref name="failure"/> is
    /// null. Not ended here (the database is unreachable), the recovery sweep ends it later.</summary>
    private async Task EndAsync(Job job, string? failure)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var services = Prepare(scope.ServiceProvider, job);
            var ended = await services.GetRequiredService<IProjectDeletionRepository>()
                .EndDeletionAsync(job.ProjectId, job.StartedAt, failure, CancellationToken.None).ConfigureAwait(false);
            if (ended && failure is not null)
                await services.GetRequiredService<IAuditService>().LogAsync("DeletionFailed", "Project", job.ProjectId,
                    $"{job.ProjectName}; kept as it was; {failure}", CancellationToken.None).ConfigureAwait(false);
            // Pushed even when not ended here (the rows went before a later step failed): the clients read the truth.
            await services.GetRequiredService<IEntityChangeNotifier>().BroadcastAsync(ResourceType.Project, job.ProjectId,
                EntityChangeOps.Updated, CancellationToken.None, organizationId: job.OrganizationId).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Mandatory: nothing above this background work would see it.
            logger.LogError(exception, "The deletion of project {ProjectId} could not be ended; the recovery sweep will end it",
                job.ProjectId);
        }
    }

    private static IServiceProvider Prepare(IServiceProvider services, Job job)
    {
        services.GetRequiredService<IProjectServerCleanupGuardSource>().Pin(job.Guards);
        if (!string.IsNullOrWhiteSpace(job.RequestedBy))
            services.GetRequiredService<IAuditActor>().ActAs(job.RequestedBy);
        return services;
    }

    /// <summary>Reads the server tasks until none runs, <see cref="TaskWait"/> at most: what is still running then is
    /// not proved removed, and the verdict says so.</summary>
    private async Task WaitForServerTasksAsync(IProjectServerCleanupService cleanup, Job job, CancellationToken ct)
    {
        if (job.ServerTaskIds.Count == 0) return;
        var deadline = timeProvider.GetUtcNow() + TaskWait;
        while (true)
        {
            var tasks = await cleanup.GetTasksAsync(job.ProjectId, job.ServerTaskIds, ct).ConfigureAwait(false);
            if (!tasks.Any(task => task.State == ProjectServerTaskState.Running) || timeProvider.GetUtcNow() >= deadline)
                return;
            await Task.Delay(PollInterval, timeProvider, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The reason shown to the user. A refusal of the deletion (a run started meanwhile) says itself; anything
    /// else is not shown as such (it may name database internals): the system log holds it.</summary>
    internal static string Describe(Exception exception, bool timedOut, bool stopping) => exception switch
    {
        ConflictException or BadRequestException or NotFoundException => exception.Message,
        OperationCanceledException when stopping => "The backend stopped before the deletion ended. The project's data is intact; delete it again.",
        OperationCanceledException when timedOut => string.Create(CultureInfo.InvariantCulture,
            $"The deletion took longer than {MaxDuration.TotalMinutes:0} minutes and was stopped. The project's data is intact; delete it again."),
        _ => "The deletion failed unexpectedly. The project's data is intact; the system log says why.",
    };

    private sealed record Job(
        int ProjectId,
        string ProjectName,
        int OrganizationId,
        IReadOnlyList<int> ServerTaskIds,
        ProjectServerCleanupGuards Guards,
        string? RequestedBy,
        DateTime StartedAt);
}
