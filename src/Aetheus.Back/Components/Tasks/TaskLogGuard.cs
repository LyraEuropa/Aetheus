// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;

namespace Aetheus.Back.Components.Tasks;

/// <inheritdoc cref="ITaskLogGuard" />
public sealed class TaskLogGuard(ITaskRepository repo, IResourceAuthorizationService authz) : ITaskLogGuard
{
    public async Task<bool> CanReadAsync(ClaimsPrincipal user, int taskId, CancellationToken ct = default)
    {
        var task = await repo.FindTaskAsync(taskId, ct).ConfigureAwait(false);
        if (task is null) return false;
        if (!TaskLogSecrecy.IsRestricted(task)) return true;
        return TaskLogSecrecy.Allows(task, await GetReaderAsync(user, task.ServerId, ct).ConfigureAwait(false));
    }

    public async Task<TaskLogReader> GetReaderAsync(ClaimsPrincipal user, int serverId, CancellationToken ct = default) => new(
        await authz.HoldsOnServerHistoryAsync(user, serverId, PermissionKeys.ServerDockerContainerEnvView, ct).ConfigureAwait(false),
        await authz.HoldsOnServerHistoryAsync(user, serverId, Permission.Write, ct).ConfigureAwait(false),
        await authz.HoldsOnServerHistoryAsync(user, serverId, Permission.Admin, ct).ConfigureAwait(false));
}
