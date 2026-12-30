// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Git;
using Aetheus.Back.Components.Projects;
using Aetheus.Back.Configuration;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.Extensions.Options;

namespace Aetheus.Back.Components.ExternalRepos;

/// <summary>
/// Scheduled refresh of external-repo mirrors.
/// Wakes once a minute and fetches every auto-sync connection whose fetch interval has elapsed.
/// </summary>
public sealed class ExternalRepoSyncService(
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<ExternalRepoSyncService> logger,
    IPostgresLeaderLease leaderLease) : LeaderBackgroundService(leaderLease, "aetheus:external-repo-sync")
{
    private static readonly TimeSpan PollInterval = BackendRuntimeDefaults.SchedulerCheckInterval;

    protected override async Task RunLeaderLoopAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollInterval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await SyncDueMirrorsAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[ExternalRepos] scheduled sync sweep failed");
            }
        }
    }

    internal async Task SyncDueMirrorsAsync(CancellationToken ct)
    {
        List<GitInternalRepo> mirrors;
        await using (var scope = scopeFactory.CreateAsyncScope())
            mirrors = await scope.ServiceProvider.GetRequiredService<IGitLightRepository>().GetAllAsync(ct).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow().UtcDateTime;

        foreach (var mirrorRepo in mirrors)
        {
            try
            {
                // A sweep can last as long as its clones: each mirror gets its own scope, so its rows are read when its turn comes.
                await using var scope = scopeFactory.CreateAsyncScope();
                await SyncIfDueAsync(mirrorRepo, now, scope.ServiceProvider, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // One failing mirror must not stop the refresh of the other mirrors.
                logger.LogError(ex, "[ExternalRepos] scheduled sync failed for repository {RepositoryId}", mirrorRepo.Id);
            }
        }
    }

    private static async Task SyncIfDueAsync(
        GitInternalRepo mirrorRepo, DateTime now, IServiceProvider services, CancellationToken ct)
    {
        if (mirrorRepo.GitConnectionId is null)
        {
            return;
        }

        var connection = await services.GetRequiredService<IGitRepository>().FindConnectionAsync(mirrorRepo.GitConnectionId.Value, ct).ConfigureAwait(false);
        if (connection is null || !connection.AutoSyncEnabled || connection.MirrorStatus == GitMirrorStatus.Syncing)
        {
            return;
        }

        var interval = TimeSpan.FromMinutes(Math.Clamp(connection.FetchIntervalMinutes, 1, 1440));
        var due = connection.LastFetchedAt is null || now - connection.LastFetchedAt.Value >= interval;
        if (!due)
        {
            return;
        }

        await services.GetRequiredService<IExternalMirrorRefresher>().RefreshRepositoryAsync(mirrorRepo.Id, ct).ConfigureAwait(false);
        // Org-scoped type: without the organization id the org members who have not joined the per-project group miss the event.
        var project = await services.GetRequiredService<IProjectRepository>().FindProjectAsync(connection.ProjectId, ct).ConfigureAwait(false);
        await services.GetRequiredService<IEntityChangeNotifier>().BroadcastAsync(ResourceType.Project, connection.ProjectId, EntityChangeOps.Updated, ct, project?.OrganizationId).ConfigureAwait(false);
    }
}
