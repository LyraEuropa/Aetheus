// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Servers;

/// <summary>Reads a page of the newest log lines of one server without reading the log of the others.</summary>
internal static class ServerNewestLogs
{
    /// <summary>The newest lines read first by time: a server that works fills its page from them, and a server that does
    /// not costs these hours of the log at most, never the whole table.</summary>
    private static readonly TimeSpan RecentWindow = TimeSpan.FromHours(6);

    /// <summary>The deepest line the newest-first read reaches; a page further down sorts the log of the server.</summary>
    internal const int Depth = 1_000;

    /// <summary>A page of a server's newest lines. Ordering the join by time walks the log of every server from its end
    /// until the page is full, so a server idle for weeks read millions of lines of the others (D23-7b). The recent lines
    /// are read that way, within <see cref="RecentWindow"/>; when they do not fill the page, the tasks that wrote last
    /// are found from (TaskId, Timestamp) and only their lines are read.</summary>
    internal static async Task<List<TaskLog>> ReadPageAsync(
        AppDbContext db, IQueryable<TaskLog> serverLines, int serverId, int page, int pageSize, DateTime now, CancellationToken ct)
    {
        var skip = (page - 1) * pageSize;
        var recentSince = now - RecentWindow;
        // Every line of the window is newer than every line before it: a full page of the window is the page.
        var recent = await Ordered(serverLines.Where(l => l.Timestamp >= recentSince))
            .Skip(skip).Take(pageSize)
            .ToListAsync(ct).ConfigureAwait(false);
        if (recent.Count == pageSize) return recent;

        for (var taskCount = page * pageSize; ; taskCount *= 4)
        {
            var latestTasks = await db.Tasks.AsNoTracking()
                .Where(task => task.ServerId == serverId)
                .Select(task => new
                {
                    task.Id,
                    LastLine = db.TaskLogs.Where(l => l.TaskId == task.Id).Max(l => (DateTime?)l.Timestamp)
                })
                .Where(task => task.LastLine != null)
                .OrderByDescending(task => task.LastLine)
                .Take(taskCount)
                .ToListAsync(ct).ConfigureAwait(false);
            var taskIds = latestTasks.ConvertAll(task => task.Id);
            var lines = serverLines.Where(l => taskIds.Contains(l.TaskId));
            var everyTaskRead = latestTasks.Count < taskCount;
            if (!everyTaskRead)
            {
                // A line newer than the last line of the oldest task kept can only belong to a task kept.
                var oldestKept = latestTasks[^1].LastLine!.Value;
                lines = lines.Where(l => l.Timestamp > oldestKept);
            }

            var items = await Ordered(lines).Skip(skip).Take(pageSize).ToListAsync(ct).ConfigureAwait(false);
            if (everyTaskRead || items.Count == pageSize) return items;
        }
    }

    internal static IOrderedQueryable<TaskLog> Ordered(IQueryable<TaskLog> lines) =>
        lines.OrderByDescending(l => l.Timestamp).ThenByDescending(l => l.Id);
}
