// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Operations;
using Aetheus.Agent.Core.Plugins;

namespace Aetheus.Agent.Core.Workers;

public sealed class AgentStartupService(
    IEnrollmentService enrollment,
    IPluginLoader pluginLoader,
    IOptions<AetheusAgentOptions> options,
    TimeProvider timeProvider,
    ILogger<AgentStartupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var workDir = options.Value.WorkDirectory;
        if (!string.IsNullOrEmpty(workDir))
        {
            Directory.CreateDirectory(workDir);
            AgentUpdateRecoveryState.RegisterStartedProcess(workDir);
        }

        await pluginLoader.LoadPluginsAsync(options.Value.PluginDirectory, stoppingToken).ConfigureAwait(false);

        await enrollment.LoadPersistedCredentialsAsync(stoppingToken).ConfigureAwait(false);

        if (enrollment.IsEnrolled)
        {
            logger.LogInformation("Agent is enrolled and ready");
            return;
        }

        logger.LogInformation("Agent not enrolled, attempting enrollment...");
        // AC-6: retry until enrolled or the host stops. Giving up after a fixed count left an agent installed
        // during a long server outage (a deployment, a VPS restart) unenrolled for the life of the process, the
        // polling and heartbeat loops waiting on IsEnrolled forever; one call a minute costs nothing.
        var delay = InitialRetryDelay;

        for (var attempt = 1; !stoppingToken.IsCancellationRequested; attempt++)
        {
            // Wrap every attempt in try/catch so an unexpected exception (network issue,
            // TLS error, etc.) does NOT crash the host. BackgroundServiceExceptionBehavior
            // defaults to StopHost and would cause a systemd restart loop, masking the
            // real cause behind a growing restart counter.
            try
            {
                if (await enrollment.EnrollAsync(stoppingToken).ConfigureAwait(false))
                    return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Enrollment attempt {Attempt} threw unexpectedly", attempt);
            }

            logger.LogWarning("Enrollment attempt {Attempt} failed, retrying in {Delay}s",
                attempt, delay.TotalSeconds);
            try
            {
                await Task.Delay(delay, timeProvider, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRetryDelay.Ticks));
        }
    }

    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(60);

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await pluginLoader.UnloadAllAsync(cancellationToken).ConfigureAwait(false);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }
}
