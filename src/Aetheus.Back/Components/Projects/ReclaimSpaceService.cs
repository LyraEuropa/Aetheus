// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Back.Components.Projects;

/// <summary>
/// Table by table, after the administrator confirmed it: each request joins a queue and is written to the audit
/// log with who asked. <see cref="ReclaimSpaceRunner"/> runs them one after the other.
/// </summary>
public sealed class ReclaimSpaceService(
    IReclaimSpaceRepository repository,
    ReclaimSpaceQueue queue,
    ReclaimSpaceSignal signal,
    IAuditService audit,
    TimeProvider timeProvider) : IReclaimSpaceService
{
    public async Task<ReclaimSpaceStatusDto> GetStatusAsync(CancellationToken ct = default)
    {
        var tasks = await queue.ReadAsync(ct).ConfigureAwait(false);
        var tables = new List<ReclaimSpaceTableDto>();
        foreach (var table in ReclaimSpaceRepository.Statements.Keys)
        {
            // Reading the size of a table being rewritten waits for the end of the rewrite (it takes a lock on
            // the table), and a queued table may start between two reads: the size measured by its task is
            // answered instead, so the page can follow the rewrite.
            var queued = tasks.FirstOrDefault(task => task.IsActive && task.Table == table);
            var bytes = queued is null
                ? await repository.GetTableBytesAsync(table, ct).ConfigureAwait(false)
                : queued.BytesBefore;
            tables.Add(new ReclaimSpaceTableDto(table, bytes));
        }
        return new ReclaimSpaceStatusDto
        {
            ActivePipelineRuns = await repository.CountActiveRunsAsync(ct).ConfigureAwait(false),
            Tables = [.. tables.OrderByDescending(table => table.Bytes ?? -1)],
            Tasks = [.. tasks.Where(task => task.IsActive), .. tasks.Where(task => !task.IsActive).OrderByDescending(task => task.CompletedAt)]
        };
    }

    public async Task RemoveAsync(Guid id, CancellationToken ct = default)
    {
        // Under the queue lock, as the runner's claim: a request is either removed or started, never both.
        var found = await queue.UpdateAsync<ReclaimSpaceTaskDto?>(tasks =>
        {
            var task = tasks.Find(item => item.Id == id);
            if (task is not { State: ReclaimSpaceState.Waiting }) return (task, false);
            tasks.Remove(task);
            return (task, true);
        }, ct).ConfigureAwait(false);

        if (found is null) throw new NotFoundException("This request is not in the queue.");
        if (found.State != ReclaimSpaceState.Waiting)
            throw new ConflictException("This request has already started: it can no longer be removed.");
        await audit.LogAsync("ReclaimSpaceRemoved", "Database", null,
            string.Create(CultureInfo.InvariantCulture, $"table={found.Table}; requested by={found.RequestedBy}"), ct)
            .ConfigureAwait(false);
    }

    public async Task<ReclaimSpaceRequestResultDto> RequestAsync(string table, string requestedBy, CancellationToken ct = default)
    {
        if (!ReclaimSpaceRepository.Statements.ContainsKey(table))
            throw new BadRequestException("Space can only be reclaimed from a table the data retention purges.");

        // A table already queued is answered before its size is read: the read would wait for a running rewrite.
        var known = (await queue.ReadAsync(ct).ConfigureAwait(false)).FirstOrDefault(task => task.IsActive && task.Table == table);
        if (known is not null) return new ReclaimSpaceRequestResultDto(known, true);
        var size = await repository.GetTableBytesAsync(table, ct).ConfigureAwait(false);

        var answer = await queue.UpdateAsync(tasks =>
        {
            var existing = tasks.FirstOrDefault(task => task.IsActive && task.Table == table);
            if (existing is not null) return (new ReclaimSpaceRequestResultDto(existing, true), false);
            var added = new ReclaimSpaceTaskDto
            {
                Id = Guid.NewGuid(),
                Table = table,
                RequestedBy = requestedBy,
                RequestedAt = timeProvider.GetUtcNow().UtcDateTime,
                BytesBefore = size
            };
            tasks.Add(added);
            return (new ReclaimSpaceRequestResultDto(added, false), true);
        }, ct).ConfigureAwait(false);

        if (answer.AlreadyRequested) return answer;
        await audit.LogAsync("ReclaimSpaceQueued", "Database", null,
            string.Create(CultureInfo.InvariantCulture, $"table={table}"), ct).ConfigureAwait(false);
        signal.Raise();
        return answer;
    }
}
