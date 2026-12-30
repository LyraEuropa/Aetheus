// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using System.Text.Json.Serialization;
using Aetheus.Back.Components.AppMonitoring;
using Aetheus.Back.Data.Entities;
using Npgsql;

namespace Aetheus.Back.Components.Projects;

/// <summary>Runs fixed per-table VACUUM FULL statements under the AGENTS.md raw-SQL exception
/// enforced by ReclaimSpaceSqlAuditTests. Reject unknown table keys before execution and read table
/// size with pg_total_relation_size.</summary>
public sealed class ReclaimSpaceRepository(AppDbContext db) : IReclaimSpaceRepository
{
    /// <summary>Maps tables purged by data retention to their fixed vacuum statements.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Statements = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [ProjectStorageTables.MetricSamples] = "VACUUM (FULL, ANALYZE) \"AppMetricSamples\"",
        [ProjectStorageTables.MetricHourly] = "VACUUM (FULL, ANALYZE) \"AppMetricHourly\"",
        [ProjectStorageTables.Logs] = "VACUUM (FULL, ANALYZE) \"AppLogEntries\"",
        [ProjectStorageTables.AnalysisMetrics] = "VACUUM (FULL, ANALYZE) \"AnalysisMetrics\"",
        [ProjectStorageTables.AnalysisComponents] = "VACUUM (FULL, ANALYZE) \"AnalysisComponents\""
    };

    internal const string SizeStatement = "SELECT pg_total_relation_size(to_regclass(@relation)) AS \"Value\"";

    /// <summary>A rewrite of a multi-gigabyte table takes minutes; the default 30 s would abort it.</summary>
    private static readonly TimeSpan VacuumTimeout = TimeSpan.FromHours(3);

    public async Task<long?> GetTableBytesAsync(string table, CancellationToken ct = default)
    {
        Require(table);
        if (!db.Database.IsRelational()) return null;
        // The statement answers one row. It is read whole and its first row taken: a First over the raw
        // statement has no ordering to name, and EF warns about it at every compilation.
        var sizes = await db.Database
            .SqlQueryRaw<long?>(SizeStatement, new NpgsqlParameter("relation", $"\"{table}\""))
            .ToListAsync(ct).ConfigureAwait(false);
        return sizes.FirstOrDefault();
    }

    public async Task VacuumFullAsync(string table, CancellationToken ct = default)
    {
        var statement = Require(table);
        if (!db.Database.IsRelational()) return;
        db.Database.SetCommandTimeout(VacuumTimeout);
        await db.Database.ExecuteSqlRawAsync(statement, ct).ConfigureAwait(false);
    }

    /// <summary>The settings row holding the queue; the monitoring summary reads it too.</summary>
    internal const string TasksKey = SpaceRewriteMarker.SettingKey;

    private static readonly JsonSerializerOptions TasksJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<List<ReclaimSpaceTaskDto>> GetTasksAsync(CancellationToken ct = default)
    {
        var value = await db.AppSettings.AsNoTracking()
            .Where(setting => setting.Key == TasksKey)
            .Select(setting => setting.Value)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (value is null) return [];
        List<ReclaimSpaceTaskDto>? tasks;
        try
        {
            tasks = JsonSerializer.Deserialize<List<ReclaimSpaceTaskDto>>(value, TasksJson);
        }
        catch (JsonException exception)
        {
            // Mandatory: the queue replaces and reports the value, which only this read holds.
            throw new ReclaimQueueUnreadableException(value, exception);
        }

        return tasks is not null && tasks.All(task => task?.Table is not null)
            ? tasks
            : throw new ReclaimQueueUnreadableException(value, null);
    }

    public async Task SaveTasksAsync(IReadOnlyList<ReclaimSpaceTaskDto> tasks, DateTime nowUtc, CancellationToken ct = default)
    {
        var value = JsonSerializer.Serialize(tasks, TasksJson);
        var row = await db.AppSettings.FirstOrDefaultAsync(setting => setting.Key == TasksKey, ct).ConfigureAwait(false);
        if (row is null)
        {
            row = new AppSetting { Key = TasksKey };
            db.AppSettings.Add(row);
        }
        else
        {
            // The row may still be tracked from an earlier save of this context, changed by someone else since.
            await db.Entry(row).ReloadAsync(ct).ConfigureAwait(false);
        }
        row.Value = value;
        row.UpdatedAt = nowUtc;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public Task<int> CountActiveRunsAsync(CancellationToken ct = default) =>
        db.PipelineRuns.AsNoTracking().CountAsync(run => !PipelineStatusFacts.Terminal.Contains(run.Status), ct);

    private static string Require(string table) =>
        Statements.TryGetValue(table, out var statement)
            ? statement
            : throw new ArgumentException($"No space can be reclaimed from table '{table}'.", nameof(table));
}
