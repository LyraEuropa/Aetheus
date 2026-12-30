// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.Servers;

namespace Aetheus.Back.Components.Servers;

/// <summary>
/// User decision of 2026-12-23: the hour of a scheduled reboot is kept, and the pipeline steps that still run then are cut
/// (<see cref="ServerRebootCut"/> says which). The whole run of a step is cancelled, with the reboot as its reason, so it
/// ends cancelled and never successful; its cleanup stays queued until the host is back (<see cref="ServerRebootProgress"/>).
/// Nothing is cut in vain: while something the reboot waits for is still at work, the steps beside it go on.
/// </summary>
internal sealed class ServerRebootWorkCutter(
    IServerRebootRepository repository, IServiceScopeFactory scopes, IAuditService audit, ILogger<ServerRebootWorkCutter> logger)
{
    /// <summary>What a deployment outside production gets after the hour, to end or to roll back.</summary>
    public static readonly TimeSpan DeploymentGrace = TimeSpan.FromMinutes(10);

    /// <summary>Cuts what runs on the server when nothing else keeps its reboot from leaving.</summary>
    public async Task CutAsync(ServerRebootSchedule schedule, DateTime occurrence, DateTime now, CancellationToken ct)
    {
        var work = await repository.GetActiveWorkAsync(schedule.ServerId, ct).ConfigureAwait(false);
        if (work.Tasks.Count == 0 || work.ProductionDeployment || work.Tasks.Exists(task => !IsCutNow(task.Cut, now - occurrence)))
            return;

        var name = await repository.GetServerNameAsync(schedule.ServerId, ct).ConfigureAwait(false)
            ?? schedule.ServerId.ToString(CultureInfo.InvariantCulture);
        foreach (var run in work.Tasks.GroupBy(task => task.RunId!.Value))
        {
            try
            {
                await CutRunAsync(schedule.ServerId, run.Key, [.. run], occurrence, ServerRebootOutcomeDetails.Cut(name), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One run that cannot be cancelled must not keep the others, nor the reboots of the other servers, waiting.
                // Its step still runs, so the reboot is postponed for it, by name, and the next pass tries again.
                logger.LogError(ex, "Run {RunId} could not be cut for the reboot of server {ServerId}", run.Key, schedule.ServerId);
            }
        }
    }

    private static bool IsCutNow(ServerRebootCut cut, TimeSpan sinceTheHour) => cut switch
    {
        ServerRebootCut.AtTheHour => true,
        ServerRebootCut.AfterTheGrace => sinceTheHour >= DeploymentGrace,
        _ => false
    };

    private async Task CutRunAsync(
        int serverId, int runId, List<ServerRebootActiveTask> tasks, DateTime occurrence, string reason, CancellationToken ct)
    {
        // Its own scope: a cancellation that fails leaves nothing half-tracked in the context of the scheduler.
        await using var scope = scopes.CreateAsyncScope();
        if (!tasks[0].RunOver
            && !await scope.ServiceProvider.GetRequiredService<IServerRebootRunCanceller>().CancelAsync(runId, reason, ct).ConfigureAwait(false))
        {
            // It ended or changed state meanwhile. A step is never cancelled alone: its run could then end successful.
            logger.LogInformation("Run {RunId} was not cut for the reboot of server {ServerId}: its state changed meanwhile", runId, serverId);
            return;
        }

        // The cancellation spares the cleanup and always() stages of a run, and its artifact collection: at the hour they are cut too.
        var service = scope.ServiceProvider.GetRequiredService<ITaskService>();
        foreach (var task in tasks)
        {
            await service.CancelTaskAsync(task.TaskId, ct).ConfigureAwait(false);
            logger.LogInformation("Step {Step} (task {TaskId}) of run {RunId} of {Pipeline} cut for the reboot of server {ServerId}",
                task.Name, task.TaskId, runId, task.PipelineName, serverId);
            await audit.LogAsync("ServerRebootTaskCut", ServerRebootScheduleService.AuditEntity, serverId,
                string.Create(CultureInfo.InvariantCulture,
                    $"occurrence {occurrence:yyyy-MM-dd HH:mm} UTC: run {runId} of {task.PipelineName}, step {task.Name} (task {task.TaskId}): {reason}"),
                ct).ConfigureAwait(false);
        }
    }
}
