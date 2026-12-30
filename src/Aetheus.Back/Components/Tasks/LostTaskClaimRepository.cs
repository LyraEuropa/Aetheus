// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Tasks;

/// <summary>
/// A29-4: the tasks a claim moved to Assigned but whose agent never received them, because the answer of the claim was
/// lost (attempt timeout of the agent's HTTP client, dropped connection) or could not be used. Nobody started them,
/// so they waited in Assigned until <c>AssignedStartTimeout</c> failed their run.
/// <para>The agent names the tasks it holds on every poll. A task of its own session that it does not hold and that never
/// started has therefore never run: it goes back to the queue, exactly as when the agent releases it, and the same
/// poll claims it again under the ordinary rules.</para>
/// <para>At most <see cref="MaxRequeues"/> times: a claim whose answer can never be delivered would otherwise come back for
/// ever, each requeue clearing the <c>AssignedAt</c> the start ceiling counts from. The next lost claim stays Assigned and
/// that ceiling ends it. The count is the task's own <c>[claim]</c> lines, written with each requeue.</para>
/// </summary>
internal sealed class LostTaskClaimRepository(AppDbContext db, TimeProvider timeProvider)
{
    /// <summary>How old a claim must be before it can be called lost: the whole budget of one claim call of the agent (30 s, retries
    /// included). Below it, an attempt the agent already gave up on may still be running here beside its retry, with
    /// a list of held tasks older than what the retry has just handed out.</summary>
    internal static readonly TimeSpan Grace = TimeSpan.FromSeconds(30);

    /// <summary>How many times one task goes back to the queue: enough for an outage of a minute or two.</summary>
    internal const int MaxRequeues = 3;

    private const string LinePrefix = "[claim] ";

    /// <summary>Puts the lost claims of this session back in the queue. Reads only when there is none.</summary>
    internal async Task RequeueAsync(
        int serverId, string agentSessionId, long fencingToken, IReadOnlyCollection<int> heldTaskIds, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var claimedBefore = now - Grace;
        // A self-update and a reboot order have their own recovery (AgentUpdateRepository, the reboot schedule).
        var lost = db.Tasks.Where(task => task.ServerId == serverId
            && task.Status == TaskExecutionStatus.Assigned
            && task.StartedAt == null
            && task.AssignedAt < claimedBefore
            && task.AssignedAgentSessionId == agentSessionId
            && task.AssignedAgentSessionFencingToken == fencingToken
            && task.Operation != OperationKind.AgentSelfUpdate
            && task.Operation != OperationKind.ServerReboot
            && !heldTaskIds.Contains(task.Id)
            && task.Logs.Count(log => log.Level == TaskLogLevel.Warning && log.Message.StartsWith(LinePrefix)) < MaxRequeues);

        foreach (var claim in await lost.AsNoTracking()
                     .Select(task => new
                     {
                         task.Id,
                         task.AssignedAt,
                         Requeues = task.Logs.Count(log => log.Level == TaskLogLevel.Warning && log.Message.StartsWith(LinePrefix))
                     })
                     .ToListAsync(ct).ConfigureAwait(false))
        {
            // One transaction: a requeue without its line would not be counted.
            await using var transaction = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false)
                : null;
            if (!await RequeueOneAsync(lost.Where(task => task.Id == claim.Id), ct).ConfigureAwait(false))
                continue;
            db.TaskLogs.Add(new TaskLog
            {
                TaskId = claim.Id,
                Level = TaskLogLevel.Warning,
                Message = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{LinePrefix}Assigned to the agent at {claim.AssignedAt:yyyy-MM-dd HH:mm:ss} UTC, but the agent does not name it among the tasks it holds and no start was recorded. The task is back in the queue ({claim.Requeues + 1} of {MaxRequeues} at most)."),
                Timestamp = now
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (transaction is not null)
                await transaction.CommitUncancellableAsync(ct).ConfigureAwait(false);
        }
    }

    // The conditions are evaluated again by the statement itself: a start that arrived meanwhile keeps its task.
    private async Task<bool> RequeueOneAsync(IQueryable<ServerTask> claim, CancellationToken ct)
    {
        if (db.Database.IsRelational())
            return await claim.ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(task => task.Status, TaskExecutionStatus.Pending)
                    .SetProperty(task => task.AssignedAt, (DateTime?)null)
                    .SetProperty(task => task.AssignedAgentSessionId, (string?)null)
                    .SetProperty(task => task.AssignedAgentSessionFencingToken, (long?)null),
                ct).ConfigureAwait(false) > 0;

        // InMemory (unit tests) does not support ExecuteUpdate.
        if (await claim.SingleOrDefaultAsync(ct).ConfigureAwait(false) is not { } task)
            return false;
        task.Status = TaskExecutionStatus.Pending;
        task.AssignedAt = null;
        task.AssignedAgentSessionId = null;
        task.AssignedAgentSessionFencingToken = null;
        return true;
    }
}
