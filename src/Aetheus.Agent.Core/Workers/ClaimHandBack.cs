// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Services;

namespace Aetheus.Agent.Core.Workers;

/// <summary>
/// Hands a claimed task this agent cannot start now back to the control plane. A refusal or a lost call is logged and goes no
/// further (A29-4): it used to end the poll, and the tasks claimed beside this one were then neither started nor handed
/// back. The control plane queues this one again when a later poll does not name it among the held tasks.
/// </summary>
internal sealed class ClaimHandBack(IServerApiClient apiClient, ILogger logger)
{
    internal async Task TryAsync(int taskId, CancellationToken stoppingToken)
    {
        try
        {
            await apiClient.ReleaseTaskAsync(taskId, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Task {TaskId} could not be handed back; a later poll reports it as not held", taskId);
        }
    }
}
