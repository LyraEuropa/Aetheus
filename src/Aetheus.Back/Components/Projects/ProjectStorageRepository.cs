// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Telemetry;

namespace Aetheus.Back.Components.Projects;

public sealed class ProjectStorageRepository(AppDbContext db) : IProjectStorageRepository
{
    public string DatabaseName => db.Database.IsRelational() ? db.Database.GetDbConnection().Database : string.Empty;

    public async Task<IReadOnlyList<ProjectStorageBudget>> GetBudgetsAsync(CancellationToken ct = default)
    {
        var rows = await db.Projects.AsNoTracking()
            .Select(project => new { project.Id, project.Name, project.StorageBudgetMegabytes, project.StorageQuotaAlertLevel })
            .ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Select(row => new ProjectStorageBudget(
            row.Id, row.Name, ProjectStorageDefaults.BudgetBytes(row.StorageBudgetMegabytes), row.StorageQuotaAlertLevel))];
    }

    public async Task<IReadOnlyList<ProjectTableRows>> CountRowsAsync(CancellationToken ct = default)
    {
        // Counted per application, then added up per project here: joining the applications first made the database carry
        // every row of the table through the join before counting it.
        var projectOfApp = await db.MonitoredApps.AsNoTracking()
            .Select(app => new { app.Id, app.ProjectId })
            .ToDictionaryAsync(app => app.Id, app => app.ProjectId, ct).ConfigureAwait(false);
        var result = new List<ProjectTableRows>();
        result.AddRange(await CountByAppAsync(ProjectStorageTables.MetricSamples,
            db.AppMetricSamples.AsNoTracking().GroupBy(row => row.MonitoredAppId)
                .Select(group => new Count(group.Key, group.LongCount())), projectOfApp, ct).ConfigureAwait(false));
        result.AddRange(await CountByAppAsync(ProjectStorageTables.MetricHourly,
            db.AppMetricHourly.AsNoTracking().GroupBy(row => row.MonitoredAppId)
                .Select(group => new Count(group.Key, group.LongCount())), projectOfApp, ct).ConfigureAwait(false));
        result.AddRange(await CountByAppAsync(ProjectStorageTables.Logs,
            db.AppLogEntries.AsNoTracking().GroupBy(row => row.MonitoredAppId)
                .Select(group => new Count(group.Key, group.LongCount())), projectOfApp, ct).ConfigureAwait(false));
        result.AddRange(await CountAsync(ProjectStorageTables.AnalysisMetrics,
            db.AnalysisMetrics.AsNoTracking().GroupBy(row => row.ProjectId)
                .Select(group => new Count(group.Key, group.LongCount())), ct).ConfigureAwait(false));
        result.AddRange(await CountAsync(ProjectStorageTables.AnalysisComponents,
            db.AnalysisComponents.AsNoTracking().GroupBy(row => row.ProjectId)
                .Select(group => new Count(group.Key, group.LongCount())), ct).ConfigureAwait(false));
        return result;
    }

    public async Task<IReadOnlyList<int>> GetAppsMeasuringADatabaseAsync(DateTime sinceUtc, CancellationToken ct = default) =>
        await db.AppMetricSamples.AsNoTracking()
            .Where(sample => sample.MetricName == DatabaseSizeMetrics.DatabaseSizeMetric && sample.Timestamp >= sinceUtc)
            .Select(sample => sample.MonitoredAppId)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);

    public async Task SetAlertLevelAsync(int projectId, int level, CancellationToken ct = default)
    {
        var project = await db.Projects.FirstOrDefaultAsync(item => item.Id == projectId, ct).ConfigureAwait(false);
        if (project is null) return;
        project.StorageQuotaAlertLevel = level;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<DateTime?> GetOldestSampleAsync(int projectId, CancellationToken ct = default) =>
        // One probe of (MonitoredAppId, Timestamp) per application, never a read of all their samples.
        (await db.MonitoredApps.AsNoTracking()
            .Where(app => app.ProjectId == projectId)
            .Select(app => db.AppMetricSamples.Where(sample => sample.MonitoredAppId == app.Id)
                .Min(sample => (DateTime?)sample.Timestamp))
            .ToListAsync(ct).ConfigureAwait(false)).Min();

    public async Task<DateTime?> GetOldestLogAsync(int projectId, CancellationToken ct = default) =>
        (await db.MonitoredApps.AsNoTracking()
            .Where(app => app.ProjectId == projectId)
            .Select(app => db.AppLogEntries.Where(log => log.MonitoredAppId == app.Id)
                .Min(log => (DateTime?)log.Timestamp))
            .ToListAsync(ct).ConfigureAwait(false)).Min();

    public async Task<int> DeleteOldestSamplesAsync(int projectId, int batchSize, CancellationToken ct = default)
    {
        // The oldest of each application, then the oldest of those: the same rows as one sort of the whole project.
        // The application is written as a range (>= and <=) and leads the sort, both on purpose. With an equality the provider
        // numbers the rows of every application of the table (ROW_NUMBER) before it joins the project. A range makes it write
        // a LATERAL join, one batch per application, and only (MonitoredAppId, Timestamp) gives that order: with an equality
        // PostgreSQL may walk the Timestamp index instead, through every older row of the other projects.
        var ids = await db.MonitoredApps.AsNoTracking()
            .Where(app => app.ProjectId == projectId)
            .SelectMany(app => db.AppMetricSamples.Where(sample => sample.MonitoredAppId >= app.Id && sample.MonitoredAppId <= app.Id)
                .OrderBy(sample => sample.MonitoredAppId).ThenBy(sample => sample.Timestamp).ThenBy(sample => sample.Id).Take(batchSize))
            .OrderBy(sample => sample.Timestamp).ThenBy(sample => sample.Id)
            .Select(sample => sample.Id).Take(batchSize)
            .ToListAsync(ct).ConfigureAwait(false);
        if (ids.Count == 0) return 0;
        if (db.Database.IsRelational())
            return await db.AppMetricSamples.Where(sample => ids.Contains(sample.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        var rows = await db.AppMetricSamples.Where(sample => ids.Contains(sample.Id)).ToListAsync(ct).ConfigureAwait(false);
        db.AppMetricSamples.RemoveRange(rows);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return rows.Count;
    }

    public async Task<int> DeleteOldestLogsAsync(int projectId, int batchSize, CancellationToken ct = default)
    {
        // Written like DeleteOldestSamplesAsync, for the same reason.
        var ids = await db.MonitoredApps.AsNoTracking()
            .Where(app => app.ProjectId == projectId)
            .SelectMany(app => db.AppLogEntries.Where(log => log.MonitoredAppId >= app.Id && log.MonitoredAppId <= app.Id)
                .OrderBy(log => log.MonitoredAppId).ThenBy(log => log.Timestamp).ThenBy(log => log.Id).Take(batchSize))
            .OrderBy(log => log.Timestamp).ThenBy(log => log.Id)
            .Select(log => log.Id).Take(batchSize)
            .ToListAsync(ct).ConfigureAwait(false);
        if (ids.Count == 0) return 0;
        if (db.Database.IsRelational())
            return await db.AppLogEntries.Where(log => ids.Contains(log.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        var rows = await db.AppLogEntries.Where(log => ids.Contains(log.Id)).ToListAsync(ct).ConfigureAwait(false);
        db.AppLogEntries.RemoveRange(rows);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return rows.Count;
    }

    private static async Task<IEnumerable<ProjectTableRows>> CountAsync(
        string table, IQueryable<Count> counts, CancellationToken ct) =>
        (await counts.ToListAsync(ct).ConfigureAwait(false))
            .Select(count => new ProjectTableRows(count.OwnerId, table, count.Rows));

    // An application created after the applications were read is counted by the next report.
    private static async Task<IEnumerable<ProjectTableRows>> CountByAppAsync(
        string table, IQueryable<Count> counts, Dictionary<int, int> projectOfApp, CancellationToken ct) =>
        (await counts.ToListAsync(ct).ConfigureAwait(false))
            .Where(count => projectOfApp.ContainsKey(count.OwnerId))
            .GroupBy(count => projectOfApp[count.OwnerId])
            .Select(project => new ProjectTableRows(project.Key, table, project.Sum(count => count.Rows)));

    /// <param name="OwnerId">The project, or the monitored application, the rows belong to.</param>
    private sealed record Count(int OwnerId, long Rows);
}
