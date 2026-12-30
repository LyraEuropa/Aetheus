// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;

namespace Aetheus.Back.Services;

/// <summary>
/// What a user may read in the task logs of one server, beyond Server Read: the logs that print a container's
/// environment (R-11 key), those of the commands a writer launches and those of the administrator's commands.
/// </summary>
public sealed record TaskLogReader(bool SeesContainerEnvironment, bool CanWrite, bool CanAdmin);

/// <summary>
/// A1206-2, A1206-3: decides who reads the log of a task whose output can hold a secret. Every reader of a
/// task log (HTTP, live stream, server-wide list) asks it after its own Server Read check; the decision looks at
/// the task itself, so the rows stored before the rule existed are covered.
/// </summary>
public interface ITaskLogGuard
{
    /// <summary>Whether <paramref name="user"/>, who may already read the server, may read this task's log; false for
    /// an unknown task.</summary>
    Task<bool> CanReadAsync(ClaimsPrincipal user, int taskId, CancellationToken ct = default);

    /// <summary>What the user may read in the logs of <paramref name="serverId"/>, for a query over all of them.</summary>
    Task<TaskLogReader> GetReaderAsync(ClaimsPrincipal user, int serverId, CancellationToken ct = default);
}
