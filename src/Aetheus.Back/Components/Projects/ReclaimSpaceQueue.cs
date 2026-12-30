// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Back.Components.Projects;

/// <summary>The stored queue of « Récupérer la place », in the order of the requests. Every change is read and
/// written under one database lock, so two requests, two backends or a request and the worker never overwrite
/// each other. A stored value that cannot be read back is replaced by an empty queue, logged and audited once.</summary>
public sealed class ReclaimSpaceQueue(
    IReclaimSpaceRepository repository,
    IPostgresLeaderLease lease,
    TimeProvider timeProvider,
    IAuditService audit,
    ILogger<ReclaimSpaceQueue> logger)
{
    internal const string LockName = "aetheus:reclaim-space-queue";

    /// <summary>How many finished requests are kept beside the waiting and running ones.</summary>
    internal const int HistorySize = 20;

    /// <summary>How much of an unreadable value is kept in the log and the audit.</summary>
    private const int ReportedCharacters = 500;

    public async Task<List<ReclaimSpaceTaskDto>> ReadAsync(CancellationToken ct)
    {
        try
        {
            return await repository.GetTasksAsync(ct).ConfigureAwait(false);
        }
        catch (ReclaimQueueUnreadableException)
        {
            // Mandatory: replaced under the lock, so a value another request wrote meanwhile is kept.
            return await UpdateAsync(tasks => (tasks, false), ct).ConfigureAwait(false);
        }
    }

    /// <summary>Applies <paramref name="change"/> to the queue and saves it when it says it changed it.</summary>
    public async Task<TResult> UpdateAsync<TResult>(
        Func<List<ReclaimSpaceTaskDto>, (TResult Result, bool Changed)> change, CancellationToken ct)
    {
        TResult result = default!;
        await lease.RunSerializedAsync(LockName, async token =>
        {
            ReclaimQueueUnreadableException? unreadable = null;
            List<ReclaimSpaceTaskDto> tasks;
            try
            {
                tasks = await repository.GetTasksAsync(token).ConfigureAwait(false);
            }
            catch (ReclaimQueueUnreadableException exception)
            {
                // Mandatory: an unreadable value would block the queue for good; it is replaced and reported below.
                unreadable = exception;
                tasks = [];
            }

            var (value, changed) = change(tasks);
            result = value;
            if (!changed && unreadable is null) return;
            Trim(tasks);
            await repository.SaveTasksAsync(tasks, timeProvider.GetUtcNow().UtcDateTime, token).ConfigureAwait(false);
            if (unreadable is not null) await ReportAsync(unreadable, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return result;
    }

    private async Task ReportAsync(ReclaimQueueUnreadableException unreadable, CancellationToken ct)
    {
        var length = unreadable.Value.Length;
        var start = length > ReportedCharacters ? unreadable.Value[..ReportedCharacters] : unreadable.Value;
        logger.LogError(unreadable,
            "The stored space reclaim queue was unreadable and has been replaced by an empty one, its requests must be made again. It held {Length} characters, starting with: {Stored}",
            length, start);
        await audit.LogAsync("ReclaimSpaceQueueReset", "Database", null,
            string.Create(CultureInfo.InvariantCulture, $"characters={length}; stored={start}"), ct).ConfigureAwait(false);
    }

    private static void Trim(List<ReclaimSpaceTaskDto> tasks)
    {
        var expired = tasks.Where(task => !task.IsActive)
            .OrderByDescending(task => task.CompletedAt)
            .Skip(HistorySize)
            .Select(task => task.Id)
            .ToHashSet();
        tasks.RemoveAll(task => expired.Contains(task.Id));
    }
}
