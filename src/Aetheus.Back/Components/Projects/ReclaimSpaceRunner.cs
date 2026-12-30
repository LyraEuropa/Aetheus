// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Npgsql;

namespace Aetheus.Back.Components.Projects;

/// <summary>
/// One request at a time, oldest first, never while a pipeline runs (the rewrite locks the table the runs write
/// their telemetry and analyses to), measured before and after, written to the audit log at the start and at the
/// end. A failed request is reported and the next one runs. A running request has no <c>StartedAt</c> until its
/// rewrite is about to begin: only a cut after that counts as an attempt.
/// </summary>
public sealed class ReclaimSpaceRunner(
    IReclaimSpaceRepository repository,
    ReclaimSpaceQueue queue,
    IAuditService audit,
    TimeProvider timeProvider,
    IPurgedTablesGate gate,
    ILogger<ReclaimSpaceRunner> logger) : IReclaimSpaceRunner
{
    /// <summary>A rewrite cut short this many times is given up: it may be what stops the server.</summary>
    internal const int MaxInterruptions = 2;

    public async Task<bool> RunNextAsync(CancellationToken ct)
    {
        var tasks = await queue.ReadAsync(ct).ConfigureAwait(false);
        if (!tasks.Any(task => task.IsActive)) return false;
        if (tasks.Any(task => task.State == ReclaimSpaceState.Running))
            await RecoverInterruptedAsync(ct).ConfigureAwait(false);
        var next = (await queue.ReadAsync(ct).ConfigureAwait(false))
            .FirstOrDefault(task => task.State == ReclaimSpaceState.Waiting);
        if (next is null) return false;
        if (!ReclaimSpaceRepository.Statements.ContainsKey(next.Table))
        {
            await RefuseUnknownTableAsync(next.Id, ct).ConfigureAwait(false);
            return true;
        }

        if (await repository.CountActiveRunsAsync(ct).ConfigureAwait(false) > 0) return false;

        var bytesBefore = await repository.GetTableBytesAsync(next.Table, ct).ConfigureAwait(false);
        // Claimed under the gate: nothing is then reading the tables, and nothing starts to until the result is stored.
        ReclaimSpaceTaskDto? claimed = null;
        await gate.HoldAsync(async token => claimed = await ChangeWaitingAsync(next.Id,
            task => task with { State = ReclaimSpaceState.Running, StartedAt = null, BytesBefore = bytesBefore }, token)
            .ConfigureAwait(false), ct).ConfigureAwait(false);
        // Removed from the queue between the two reads: the next one is looked for.
        if (claimed is null) return true;

        var started = await BeginAsync(claimed, ct).ConfigureAwait(false);
        var result = await RewriteAsync(started, ct).ConfigureAwait(false);
        // The rewrite is over: its result is stored even when the backend is stopping.
        await StoreAsync(result, CancellationToken.None).ConfigureAwait(false);
        await audit.LogAsync(
            result.State == ReclaimSpaceState.Succeeded ? "ReclaimSpaceCompleted" : "ReclaimSpaceFailed", "Database", null,
            string.Create(CultureInfo.InvariantCulture,
                $"table={result.Table}; requested by={result.RequestedBy}; before={result.BytesBefore} bytes; after={result.BytesAfter} bytes{(result.Error is null ? string.Empty : "; error=" + result.Error)}"),
            CancellationToken.None).ConfigureAwait(false);
        return true;
    }

    /// <summary>Writes the start to the audit log, then stores the time the rewrite begins. When either fails, no
    /// rewrite was attempted: the request waits again in its place and no attempt is counted.</summary>
    private async Task<ReclaimSpaceTaskDto> BeginAsync(ReclaimSpaceTaskDto claimed, CancellationToken ct)
    {
        var begun = false;
        try
        {
            await audit.LogAsync("ReclaimSpaceStarted", "Database", null,
                string.Create(CultureInfo.InvariantCulture,
                    $"table={claimed.Table}; requested by={claimed.RequestedBy}; before={claimed.BytesBefore} bytes"), ct).ConfigureAwait(false);
            var started = claimed with { StartedAt = timeProvider.GetUtcNow().UtcDateTime };
            await StoreAsync(started, ct).ConfigureAwait(false);
            begun = true;
            return started;
        }
        finally
        {
            if (!begun)
                await StoreAsync(claimed with { State = ReclaimSpaceState.Waiting }, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private Task<ReclaimSpaceTaskDto?> ChangeWaitingAsync(
        Guid id, Func<ReclaimSpaceTaskDto, ReclaimSpaceTaskDto> change, CancellationToken ct) =>
        queue.UpdateAsync<ReclaimSpaceTaskDto?>(tasks =>
        {
            var index = tasks.FindIndex(item => item.Id == id && item.State == ReclaimSpaceState.Waiting);
            if (index < 0) return (null, false);
            tasks[index] = change(tasks[index]);
            return (tasks[index], true);
        }, ct);

    private async Task RefuseUnknownTableAsync(Guid id, CancellationToken ct)
    {
        var refused = await ChangeWaitingAsync(id, task => task with
        {
            State = ReclaimSpaceState.Failed,
            CompletedAt = timeProvider.GetUtcNow().UtcDateTime,
            Failure = ReclaimSpaceFailure.UnknownTable
        }, ct).ConfigureAwait(false);
        if (refused is null) return;
        await audit.LogAsync("ReclaimSpaceFailed", "Database", null,
            string.Create(CultureInfo.InvariantCulture,
                $"table={refused.Table}; requested by={refused.RequestedBy}; error=not a table the data retention purges, nothing was done"), ct)
            .ConfigureAwait(false);
    }

    /// <summary>A stop of the backend or a change of leader cancels the rewrite and leaves the request « running »:
    /// the next leader puts it back in its place, and gives it up after <see cref="MaxInterruptions"/> cuts.</summary>
    private async Task<ReclaimSpaceTaskDto> RewriteAsync(ReclaimSpaceTaskDto started, CancellationToken ct)
    {
        try
        {
            await repository.VacuumFullAsync(started.Table, ct).ConfigureAwait(false);
            return started with
            {
                State = ReclaimSpaceState.Succeeded,
                BytesAfter = await repository.GetTableBytesAsync(started.Table, ct).ConfigureAwait(false),
                CompletedAt = timeProvider.GetUtcNow().UtcDateTime
            };
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            // Mandatory: a failed rewrite is reported on the page and in the audit, never lost, and the queue goes on.
            logger.LogError(exception, "Reclaiming the space of {Table} failed", started.Table);
            return started with
            {
                State = ReclaimSpaceState.Failed,
                CompletedAt = timeProvider.GetUtcNow().UtcDateTime,
                Failure = Classify(exception),
                Error = exception.Message
            };
        }
    }

    internal static ReclaimSpaceFailure Classify(Exception exception) => exception switch
    {
        PostgresException { SqlState: PostgresErrorCodes.DiskFull } => ReclaimSpaceFailure.DiskFull,
        PostgresException { SqlState: PostgresErrorCodes.QueryCanceled } => ReclaimSpaceFailure.TimedOut,
        TimeoutException => ReclaimSpaceFailure.TimedOut,
        { InnerException: TimeoutException } => ReclaimSpaceFailure.TimedOut,
        _ => ReclaimSpaceFailure.Database
    };

    private async Task RecoverInterruptedAsync(CancellationToken ct)
    {
        var given = await queue.UpdateAsync(tasks =>
        {
            var lost = new List<ReclaimSpaceTaskDto>();
            var changed = false;
            for (var index = 0; index < tasks.Count; index++)
            {
                var task = tasks[index];
                if (task.State != ReclaimSpaceState.Running) continue;
                changed = true;
                // Without a start time the rewrite never began: the cut is not an attempt.
                var interruptions = task.StartedAt is null ? task.Interruptions : task.Interruptions + 1;
                if (interruptions < MaxInterruptions)
                {
                    tasks[index] = task with { State = ReclaimSpaceState.Waiting, StartedAt = null, Interruptions = interruptions };
                    continue;
                }
                tasks[index] = task with
                {
                    State = ReclaimSpaceState.Failed,
                    CompletedAt = timeProvider.GetUtcNow().UtcDateTime,
                    Failure = ReclaimSpaceFailure.Interrupted,
                    Interruptions = interruptions
                };
                lost.Add(tasks[index]);
            }
            return (lost, changed);
        }, ct).ConfigureAwait(false);

        foreach (var task in given)
            await audit.LogAsync("ReclaimSpaceFailed", "Database", null,
                string.Create(CultureInfo.InvariantCulture,
                    $"table={task.Table}; requested by={task.RequestedBy}; error=the rewrite was cut short {task.Interruptions} times before its result was recorded"), ct)
                .ConfigureAwait(false);
    }

    private Task<bool> StoreAsync(ReclaimSpaceTaskDto task, CancellationToken ct) =>
        queue.UpdateAsync(tasks =>
        {
            var index = tasks.FindIndex(item => item.Id == task.Id);
            if (index < 0) tasks.Add(task);
            else tasks[index] = task;
            return (true, true);
        }, ct);
}
