// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Configuration;

namespace Aetheus.Back.Components.Projects;

/// <summary>Reads nuget.org for the published packages at startup then once an hour, on the leader backend only, so that no
/// page view ever does.</summary>
public sealed class ProjectNuGetPackageWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<ProjectNuGetPackageWorker> logger,
    IPostgresLeaderLease leaderLease) : LeaderBackgroundService(leaderLease, LeaseName)
{
    internal const string LeaseName = "aetheus:project-nuget-package";

    protected override async Task RunLeaderLoopAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(BackendRuntimeDefaults.MaintenanceInterval);
        do
        {
            await RefreshAsync(stoppingToken).ConfigureAwait(false);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    /// <summary>One reading of every published package; a failure is logged and the next one runs.</summary>
    internal async Task RefreshAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IProjectNuGetPackageService>()
                .RefreshAllAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            logger.LogDebug("Published package reading stopped: the host is shutting down");
        }
        catch (Exception exception)
        {
            // Mandatory: a failed reading must not stop the next one.
            logger.LogError(exception, "Published package reading failed");
        }
    }
}
