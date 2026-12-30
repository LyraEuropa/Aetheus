// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Projects;

/// <summary>Empties the « Récupérer la place » queue on the leader backend: it wakes when a request is made and
/// looks again every <see cref="Interval"/>, for a request waiting for the pipeline runs to end.</summary>
public sealed class ReclaimSpaceQueueWorker(
    IServiceScopeFactory scopeFactory,
    ReclaimSpaceSignal signal,
    ILogger<ReclaimSpaceQueueWorker> logger,
    IPostgresLeaderLease leaderLease) : LeaderBackgroundService(leaderLease, LeaseName)
{
    internal const string LeaseName = "aetheus:reclaim-space-worker";

    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task RunLeaderLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // The first wait also lets the host finish starting.
                await signal.WaitAsync(Interval, stoppingToken).ConfigureAwait(false);
                await DrainAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                // Mandatory: a failed pass must not stop the next one.
                logger.LogError(exception, "Running the space reclaim queue failed");
            }
        }
    }

    /// <summary>Runs the queued requests, each in its own scope, until none can run.</summary>
    internal async Task DrainAsync(CancellationToken ct)
    {
        bool ran;
        do
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            ran = await scope.ServiceProvider.GetRequiredService<IReclaimSpaceRunner>().RunNextAsync(ct).ConfigureAwait(false);
        }
        while (ran);
    }
}
