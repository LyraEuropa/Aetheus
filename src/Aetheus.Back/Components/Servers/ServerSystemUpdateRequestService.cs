// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Back.Components.Tasks;

namespace Aetheus.Back.Components.Servers;

/// <summary>R15-8: the system updates of a Linux server ordered from its page by a user holding
/// <see cref="PermissionKeys.ServerSystemUpgrade"/> on it (checked by the controller).</summary>
public interface IServerSystemUpdateRequestService
{
    /// <summary>Orders the updates now, or throws the refusal (<see cref="ServerSystemUpdateErrorCodes"/>).</summary>
    Task<ServerSystemUpdateOrderedDto> OrderAsync(int serverId, string actor, CancellationToken ct);
}

/// <summary>
/// R15-8: the on-demand twin of <see cref="ServerSystemUpdateScheduler"/>'s nightly order (O-36). It creates the very same
/// typed task (<see cref="OperationKind.SystemUpdateBeforeReboot"/>), so the agent runs the same exact sudoers command and
/// root unit, with the same apt lock and the same report; no new privileged path exists. It is refused on a Windows
/// server, when the agent does not announce the <c>host.system-update</c> grant, while any task is open on the server
/// (a reboot order included) or an unfinished pipeline run holds it, and while the agent's last reading says packages are
/// being installed. The order carries a short start deadline (<see cref="ServerSystemUpdateOrder.OnDemandStartWindowMinutes"/>)
/// and the on-demand marker; it never orders a reboot: when the host asks for one afterwards, the reboot schedule (O-31)
/// decides, as for any other reading. While the order is open it holds the server like the nightly one: no stage is
/// dispatched there and the reboot scheduler waits.
/// <para>Two orders at once (a double click, two tabs) are serialized by <see cref="s_orderGate"/>: the busy check and the
/// insert run under one process-wide gate, so the second one sees the first one's open task and is refused as busy.
/// Residual risk, accepted: the gate covers only this service in this process, so a task queued at the same instant by
/// another path (the nightly scheduler, a pipeline dispatch) or by a second backend replica (the short blue-green
/// overlap) can still land between the check and the insert. Closing it would need a database-level guard (a partial
/// unique index or an advisory lock), out of proportion for a rare human action.</para>
/// </summary>
internal sealed class ServerSystemUpdateRequestService(
    IServerRebootRepository repository, ITaskService taskService, IAuditService audit, TimeProvider clock,
    ILogger<ServerSystemUpdateRequestService> logger) : IServerSystemUpdateRequestService
{
    // On-demand orders are rare human actions: one gate for every server is enough and has nothing to evict.
    private static readonly SemaphoreSlim s_orderGate = new(1, 1);

    public async Task<ServerSystemUpdateOrderedDto> OrderAsync(int serverId, string actor, CancellationToken ct)
    {
        await s_orderGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await OrderUnderGateAsync(serverId, actor, ct).ConfigureAwait(false);
        }
        finally
        {
            s_orderGate.Release();
        }
    }

    private async Task<ServerSystemUpdateOrderedDto> OrderUnderGateAsync(int serverId, string actor, CancellationToken ct)
    {
        var windows = await repository.IsWindowsServerAsync(serverId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Server {serverId} not found.");
        if (windows)
            throw new BadRequestException(
                $"Server {serverId} runs Windows: Aetheus updates the system of Linux servers only.",
                code: ServerSystemUpdateErrorCodes.WindowsServer);

        var capabilities = await repository.GetAgentCapabilitiesJsonAsync(serverId, ct).ConfigureAwait(false);
        if (!AgentCapabilities.IsDeclared(capabilities, AgentCapabilities.HostSystemUpdate))
            throw new BadRequestException(
                $"The agent of server {serverId} has no system update grant (installer option --enable-host-system-update).",
                code: ServerSystemUpdateErrorCodes.NotGranted);

        var busy = await repository.FindOpenTaskNameAsync(serverId, ct).ConfigureAwait(false)
            ?? await repository.FindRunHoldingServerAsync(serverId, ct).ConfigureAwait(false);
        if (busy is not null)
            throw new ConflictException($"Server {serverId} is busy: {busy}.", ServerSystemUpdateErrorCodes.ServerBusy);

        var reading = MachineRebootRecorder.Read(await repository.GetMachineRebootJsonAsync(serverId, ct).ConfigureAwait(false));
        if (reading is not null && (reading.SystemUpdateRunning || reading.PackageActivity is { Length: > 0 }))
            throw new ConflictException(
                $"Packages are being installed on server {serverId}: {reading.PackageActivity ?? "the system update unit runs"}.",
                ServerSystemUpdateErrorCodes.PackagesBusy);

        var notAfter = clock.GetUtcNow().UtcDateTime.AddMinutes(ServerSystemUpdateOrder.OnDemandStartWindowMinutes);
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ServerSystemUpdateOrder.NotAfterEnvVar] = notAfter.ToString("o", CultureInfo.InvariantCulture),
            [ServerSystemUpdateOrder.OnDemandEnvVar] = "1"
        };
        var order = ServerTaskFactory.Operation(serverId, ServerTaskNames.SystemUpdateOnDemand,
            OperationKind.SystemUpdateBeforeReboot, target: "-", env, timeoutSeconds: ServerSystemUpdateOrder.TimeoutSeconds);
        await repository.AddTaskAsync(order, ct).ConfigureAwait(false);
        await taskService.NotifyTaskQueuedAsync(order, ct: ct).ConfigureAwait(false);
        logger.LogInformation("System updates of server {ServerId} ordered on demand as task {TaskId}", serverId, order.Id);
        await audit.LogAsync("ServerSystemUpdateRequested", ServerRebootScheduleService.AuditEntity, serverId,
            string.Create(CultureInfo.InvariantCulture, $"task {order.Id}, by {actor}"), ct).ConfigureAwait(false);
        return new ServerSystemUpdateOrderedDto { TaskId = order.Id };
    }
}
