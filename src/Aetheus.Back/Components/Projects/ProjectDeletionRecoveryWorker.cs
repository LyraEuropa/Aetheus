// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Projects;

/// <summary> Recette R-74: a backend that stopped hard while it deleted a project in the background (a crash, a
/// killed process) leaves the project « being deleted » with nobody to end it: its tile would wait forever and a new
/// deletion would be refused. Once a minute, on the leader backend, a deletion started longer ago than any deletion
/// lasts (<see cref="StaleAfter"/>, twice <see cref="ProjectDeletionStarter.MaxDuration"/>) is ended as failed: its
/// transaction never committed, so the project is intact, and it can be deleted again. </summary>
public sealed class ProjectDeletionRecoveryWorker(
    IServiceScopeFactory scopeFactory,
    ProjectDeletionTracker tracker,
    TimeProvider timeProvider,
    ILogger<ProjectDeletionRecoveryWorker> logger,
    IPostgresLeaderLease leaderLease) : LeaderBackgroundService(leaderLease, LeaseName)
{
    internal const string LeaseName = "aetheus:project-deletion-recovery";

    internal static readonly TimeSpan StaleAfter = ProjectDeletionStarter.MaxDuration * 2;

    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    internal const string StaleReason = "The backend that ran the deletion stopped before it ended. The project's data is intact; delete it again.";

    protected override async Task RunLeaderLoopAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            await SweepAsync(stoppingToken).ConfigureAwait(false);
    }

    /// <summary>One sweep: returns how many deletions it ended. A failure is logged and the next sweep runs.</summary>
    internal async Task<int> SweepAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var repo = services.GetRequiredService<IProjectDeletionRepository>();
            var stale = await repo.GetStaleDeletionsAsync(timeProvider.GetUtcNow().UtcDateTime - StaleAfter, ct).ConfigureAwait(false);
            var ended = 0;
            foreach (var deletion in stale.Where(item => !tracker.IsRunning(item.ProjectId)))
            {
                if (!await repo.EndDeletionAsync(deletion.ProjectId, deletion.StartedAt, StaleReason, ct).ConfigureAwait(false))
                    continue;
                ended++;
                logger.LogWarning("The background deletion of project {ProjectId} ({ProjectName}) started at {StartedAt} never ended; the project is back as it was",
                    deletion.ProjectId, deletion.ProjectName, deletion.StartedAt);
                await services.GetRequiredService<IAuditService>().LogAsync("DeletionFailed", "Project", deletion.ProjectId,
                    $"{deletion.ProjectName}; kept as it was; {StaleReason}", ct).ConfigureAwait(false);
                await services.GetRequiredService<IEntityChangeNotifier>().BroadcastAsync(ResourceType.Project, deletion.ProjectId,
                    EntityChangeOps.Updated, ct, organizationId: deletion.OrganizationId).ConfigureAwait(false);
            }
            return ended;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // shutting down
            return 0;
        }
        catch (Exception exception)
        {
            // Mandatory: a failed sweep must not stop the next one.
            logger.LogError(exception, "Project deletion recovery sweep failed");
            return 0;
        }
    }
}
