// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Projects;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Aetheus.Shared.Components.Pipelines;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Aetheus.Back.IntegrationTests;

/// <summary>D23-7b: the reads that production answered in seconds were rewritten to read less. On a real PostgreSQL each one
/// must return what the plain query it replaces returns, and the partial indexes must match the SQL EF Core writes (a filter
/// that differs by a character is silently never used).</summary>
public sealed class LargeTableReadsIntegrationTests(PostgresFixture fixture) : RelationalTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Noon = Now.UtcDateTime;
    private const string ReservedLine = "reserved ";

    [Theory]
    [InlineData(1)] // works now: the recent window fills its pages
    [InlineData(2)] // idle for weeks, many tasks, lines written at the same instant
    [InlineData(3)] // idle, a single task holding every line
    [InlineData(4)] // idle, tasks that ended on directive lines only
    [InlineData(5)] // never ran anything
    [InlineData(6)] // idle, the task that wrote last ended on a directive days after its last visible line
    [InlineData(7)] // idle, tasks that all ended at the same instant
    [InlineData(8)] // idle, some lines reserved to whoever may read a container's environment or administer the server
    public async Task ThePagesOfAServerLog_AreTheOnesOfThePlainSort(int serverId)
    {
        var ct = TestContext.Current.CancellationToken;
        await ResetAndMigrateAsync();
        await SeedLogsAsync(ct);
        await using var db = NewContext();
        var repository = new ServerRepository(db, new FakeTimeProvider(Now));
        var lines = await db.TaskLogs.AsNoTracking()
            .Where(log => log.Task.ServerId == serverId && !log.Message.StartsWith("##aetheus["))
            .OrderByDescending(log => log.Timestamp).ThenByDescending(log => log.Id)
            .Select(log => new { log.Id, Reserved = log.Message.StartsWith(ReservedLine) }).ToListAsync(ct);
        Assert.Equal(serverId == 8, lines.Exists(line => line.Reserved));

        foreach (var (reader, expected) in new[]
        {
            (new TaskLogReader(SeesContainerEnvironment: true, CanWrite: true, CanAdmin: true), lines.ConvertAll(line => line.Id)),
            (new TaskLogReader(SeesContainerEnvironment: false, CanWrite: false, CanAdmin: false), lines.Where(line => !line.Reserved).Select(line => line.Id).ToList())
        })
            foreach (var pageSize in new[] { 1, 7, 50, 200 })
                for (var page = 1; page <= expected.Count / pageSize + 2; page = page < 12 ? page + 1 : page * 3)
                {
                    var (items, total) = await repository.GetLogsPagedAsync(serverId, reader, page, pageSize, ct: ct);
                    Assert.Equal(expected.Skip((page - 1) * pageSize).Take(pageSize), items.Select(log => log.Id));
                    Assert.Equal(expected.Count, total);
                }
    }

    [Fact]
    public async Task ThePartialIndexes_MatchTheConditionsEfCoreWrites()
    {
        var ct = TestContext.Current.CancellationToken;
        await ResetAndMigrateAsync();

        Assert.True(await ScansOfAsync("IX_TaskLogs_TaskId_Level_Lines", db => db.TaskLogs
            .Where(log => log.TaskId == 1 && !log.Message.StartsWith("##aetheus["))
            .GroupBy(log => log.TaskId).Select(group => group.Count()), ct) > 0);
        Assert.True(await ScansOfAsync("IX_PipelineRuns_PipelineId_StartedAt_PublicAddress", db => db.PipelineRuns
            .Where(run => run.PipelineId == 1
                && (run.ResolvedVariablesJson!.Contains("BG_PUBLIC_ORIGIN") || run.ResolvedVariablesJson.Contains("PUBLIC_APP_URL")))
            .OrderByDescending(run => run.StartedAt).Select(run => run.Id), ct) > 0);
    }

    [Fact]
    public async Task TheRecentRunsOfAProject_ShowWhatTheFullRunsShowed()
    {
        var ct = TestContext.Current.CancellationToken;
        await ResetAndMigrateAsync();
        await using var db = NewContext();
        var organization = new Organization { Name = "Zz runs", Slug = "zz-runs" };
        var alive = new Server { Name = "alive", Hostname = "alive", Organization = organization, OsDescription = "Debian 13" };
        var deleted = new Server { Name = "deleted", Hostname = "deleted", Organization = organization, DeletedAt = Noon };
        Pipeline NewPipeline(string name, int runs) => new()
        {
            Name = name,
            YamlDefinition = "name: " + name,
            Runs = [.. Enumerable.Range(1, runs).Select(number => new PipelineRun
            {
                BuildNumber = number,
                Status = number % 3 == 0 ? PipelineStatus.Failed : PipelineStatus.Success,
                StartedAt = Noon.AddHours(number),
                CompletedAt = number % 4 == 0 ? null : Noon.AddHours(number).AddMinutes(5),
                YamlSnapshot = "name: " + name,
                StepRuns = number % 5 == 0 ? [] :
                [
                    new PipelineStepRun { StepName = "late", Order = 3, Server = alive },
                    new PipelineStepRun { StepName = "system", Order = 0, IsSystem = true, Server = alive },
                    new PipelineStepRun { StepName = "waiting", Order = 1 },
                    new PipelineStepRun { StepName = "first", Order = 2, Server = number % 2 == 0 ? alive : deleted }
                ]
            })]
        };
        var project = new Project { Name = "Zz runs", Organization = organization, Pipelines = [NewPipeline("busy", 14), NewPipeline("new", 3), NewPipeline("never", 0)] };
        db.AddRange(project, new Project { Name = "Zz other", Organization = organization, Pipelines = [NewPipeline("other", 5)] });
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        // The query the page used: ten full runs of each pipeline, with the first step an agent took and its server.
        var full = await db.Projects.AsNoTracking().Where(item => item.Id == project.Id)
            .Include(item => item.Pipelines)
                .ThenInclude(pipeline => pipeline.Runs.OrderByDescending(run => run.StartedAt).Take(10))
                    .ThenInclude(run => run.StepRuns.Where(step => !step.IsSystem && step.ServerId != null).OrderBy(step => step.Order).Take(1))
                        .ThenInclude(step => step.Server)
            .AsSplitQuery().SingleAsync(ct);

        var read = await db.Projects.AsNoTracking().Include(item => item.Pipelines).SingleAsync(item => item.Id == project.Id, ct);
        await ProjectRecentRuns.AttachAsync(db, read, ct);

        var shown = Shown(read);
        Assert.Equal(13, shown.Count);
        Assert.Contains(shown, line => line.Contains("Debian 13", StringComparison.Ordinal));
        Assert.Equal(Shown(full), shown);

        static List<string> Shown(Project item) => [.. item.Pipelines.OrderBy(pipeline => pipeline.Id).SelectMany(pipeline => pipeline.Runs.Select(run =>
        {
            var step = run.StepRuns.FirstOrDefault(candidate => !candidate.IsSystem && candidate.ServerId != null);
            return $"{pipeline.Name} {run.Id} {run.BuildNumber} {run.Status} {run.StartedAt:O} {run.CompletedAt:O} {step?.Id} {step?.ServerId} {step?.Server?.Name ?? "-"} {step?.Server?.OsDescription ?? "-"}";
        }))];
    }

    [Fact]
    public async Task TheStorageFigures_AddUpTheApplicationsOfAProject_AndThePurgeTakesItsOldestRows()
    {
        var ct = TestContext.Current.CancellationToken;
        await ResetAndMigrateAsync();
        await using var db = NewContext();
        var organizationId = await db.Organizations.OrderBy(item => item.Id).Select(item => item.Id).FirstOrDefaultAsync(ct);
        Project NewProject(string name) => organizationId == 0
            ? new Project { Name = name, Organization = new Organization { Name = "Org " + name, Slug = "org-" + name.ToLowerInvariant() } }
            : new Project { Name = name, OrganizationId = organizationId };
        var first = NewProject("First");
        var other = NewProject("Other");
        var web = new MonitoredApp { Name = "web", Project = first };
        var api = new MonitoredApp { Name = "api", Project = first };
        db.AddRange(first, other, web, api, new MonitoredApp { Name = "empty", Project = other });
        // Each application holds more rows than a batch, so its newest rows are not its oldest ones.
        for (var minute = 0; minute < 12; minute++)
        {
            db.AppMetricSamples.Add(new AppMetricSample { MonitoredApp = minute % 2 == 0 ? web : api, MetricName = "m" + minute, Timestamp = Noon.AddMinutes(minute) });
            db.AppLogEntries.Add(new AppLogEntry { MonitoredApp = minute % 2 == 0 ? api : web, Body = "m" + minute, Timestamp = Noon.AddMinutes(minute) });
        }
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        var repository = new ProjectStorageRepository(db);

        var rows = await repository.CountRowsAsync(ct);
        Assert.Equal([new ProjectTableRows(first.Id, ProjectStorageTables.MetricSamples, 12), new ProjectTableRows(first.Id, ProjectStorageTables.Logs, 12)], rows);
        Assert.Equal(Noon, await repository.GetOldestSampleAsync(first.Id, ct));
        Assert.Equal(Noon, await repository.GetOldestLogAsync(first.Id, ct));
        Assert.Null(await repository.GetOldestSampleAsync(other.Id, ct));
        Assert.Null(await repository.GetOldestLogAsync(other.Id, ct));

        var kept = Enumerable.Range(3, 9).Select(minute => "m" + minute);
        Assert.Equal(3, await repository.DeleteOldestSamplesAsync(first.Id, 3, ct));
        Assert.Equal(3, await repository.DeleteOldestLogsAsync(first.Id, 3, ct));
        Assert.Equal(kept, await db.AppMetricSamples.OrderBy(row => row.Timestamp).Select(row => row.MetricName).ToListAsync(ct));
        Assert.Equal(kept, await db.AppLogEntries.OrderBy(row => row.Timestamp).Select(row => row.Body).ToListAsync(ct));
        Assert.Equal(0, await repository.DeleteOldestSamplesAsync(other.Id, 3, ct));
    }

    [Fact]
    public async Task ThePurge_ReadsTheRowsOfItsOwnApplicationsOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        await ResetAndMigrateAsync();
        int projectId;
        await using (var db = NewContext())
        {
            var organization = new Organization { Name = "Zz purge", Slug = "zz-purge" };
            var others = new Project { Name = "Zz others", Organization = organization };
            var purged = new Project { Name = "Zz purged", Organization = organization };
            // The other applications come first by id and hold the oldest rows.
            var otherApps = Enumerable.Range(1, 5).Select(number => new MonitoredApp { Name = "other-" + number, Project = others }).ToArray();
            db.AddRange(otherApps);
            await db.SaveChangesAsync(ct);
            var apps = new[] { new MonitoredApp { Name = "web", Project = purged }, new MonitoredApp { Name = "api", Project = purged } };
            db.AddRange(apps);
            AddRows(otherApps, 2_000, Noon.AddDays(-9));
            AddRows(apps, 400, Noon.AddDays(-1));
            await db.SaveChangesAsync(ct);
            await AnalyzeAsync((NpgsqlConnection)db.Database.GetDbConnection());

            // The applications write in turn, as they do in production.
            void AddRows(MonitoredApp[] writers, int minutes, DateTime from)
            {
                for (var minute = 0; minute < minutes; minute++)
                    foreach (var app in writers)
                    {
                        db.AppMetricSamples.Add(new AppMetricSample { MonitoredApp = app, MetricName = "m", Timestamp = from.AddMinutes(minute) });
                        db.AppLogEntries.Add(new AppLogEntry { MonitoredApp = app, Body = new string('b', 200), Timestamp = from.AddMinutes(minute) });
                    }
            }
            projectId = purged.Id;
        }

        const int batch = 50;
        await AssertReadsABatchPerApplicationAsync("AppMetricSamples", repository => repository.DeleteOldestSamplesAsync(projectId, batch, ct));
        await AssertReadsABatchPerApplicationAsync("AppLogEntries", repository => repository.DeleteOldestLogsAsync(projectId, batch, ct));

        // The rows the purge itself reads, counted by PostgreSQL in its transaction. A table this small would be scanned
        // whatever the query says, so the scans are priced out: what remains is what the query lets an index bound. Random
        // reads cost more, which draws the planner to the Timestamp index, as the size of the table does in production.
        async Task AssertReadsABatchPerApplicationAsync(string table, Func<ProjectStorageRepository, Task<int>> purge)
        {
            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(ConnectionString + ";Options=-c enable_seqscan=off -c enable_bitmapscan=off -c random_page_cost=40").Options);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            Assert.Equal(batch, await purge(new ProjectStorageRepository(db)));
            await using var read = new NpgsqlCommand(
                "SELECT seq_tup_read + idx_tup_fetch FROM pg_stat_xact_user_tables WHERE relname = @table",
                (NpgsqlConnection)db.Database.GetDbConnection());
            read.Parameters.AddWithValue("table", table);
            var rows = (long)(await read.ExecuteScalarAsync(ct))!;
            await transaction.CommitAsync(ct);
            // A batch for each of the two applications, the batch deleted, and the few rows a sort reads ahead; the project
            // holds 800 rows and the table 10 800.
            Assert.InRange(rows, 3 * batch, 5 * batch);
        }

        async Task AnalyzeAsync(NpgsqlConnection connection)
        {
            await connection.OpenAsync(ct);
            await using var analyze = new NpgsqlCommand("ANALYZE \"AppMetricSamples\", \"AppLogEntries\"", connection);
            await analyze.ExecuteNonQueryAsync(ct);
        }

        await using var after = NewContext();
        Assert.Equal(750, await after.AppMetricSamples.CountAsync(row => row.MonitoredApp.ProjectId == projectId, ct));
        Assert.Equal(10_000, await after.AppMetricSamples.CountAsync(row => row.MonitoredApp.ProjectId != projectId, ct));
        Assert.Equal(750, await after.AppLogEntries.CountAsync(row => row.MonitoredApp.ProjectId == projectId, ct));
        Assert.Equal(10_000, await after.AppLogEntries.CountAsync(row => row.MonitoredApp.ProjectId != projectId, ct));
    }

    private async Task SeedLogsAsync(CancellationToken ct)
    {
        await using var db = NewContext();
        var organization = new Organization { Name = "Zz logs", Slug = "zz-logs" };
        var servers = Enumerable.Range(1, 8).Select(id => new Server { Id = id, Name = "zz-" + id, Hostname = "zz-" + id, Organization = organization }).ToArray();
        db.Servers.AddRange(servers);
        var written = new List<(TaskLog Line, DateTime At)>();
        void AddTask(int server, params (DateTime At, string Message)[] lines) => AddTaskOf(server, OperationKind.None, "zz", lines);
        void AddTaskOf(int server, OperationKind operation, string name, params (DateTime At, string Message)[] lines)
        {
            var logs = lines.Select(line => (Line: new TaskLog { Message = line.Message }, line.At)).ToList();
            written.AddRange(logs);
            db.Tasks.Add(new ServerTask { Server = servers[server - 1], Operation = operation, Name = name, Logs = [.. logs.Select(log => log.Line)] });
        }

        for (var task = 0; task < 60; task++)
        {
            var at = Noon.AddMinutes(-task * 10);
            AddTask(1, (at, "start"), (at.AddSeconds(1), "##aetheus[group]"), (at.AddSeconds(2), "end"));
            // Two tasks out of three share their instants, so a page boundary falls among equal timestamps.
            var idle = Noon.AddDays(-30).AddHours(-(task / 3 * 3));
            AddTask(2, (idle, "a"), (idle, "b"), (idle.AddDays(-task % 5), "c"), (idle.AddSeconds(1), "##aetheus[end]"));
            AddTask(4, (Noon.AddDays(-10).AddMinutes(-task), task % 20 == 0 ? "visible" : "##aetheus[only]"));
            var mixed = Noon.AddDays(-15).AddMinutes(-task);
            if (task % 4 == 0) AddTaskOf(8, OperationKind.None, "Docker inspect - zz", (mixed, ReservedLine + "environment"));
            else if (task % 4 == 1) AddTaskOf(8, OperationKind.TeamspeakGetLogs, "zz", (mixed, "started"), (mixed, ReservedLine + "TOKEN=zz"));
            else AddTask(8, (mixed, "token=zz printed by an ordinary task"), (mixed, "##aetheus[end]"));
        }
        AddTask(6, (Noon.AddDays(-12), "older visible line"), (Noon.AddDays(-10), "##aetheus[end]"));
        AddTask(6, (Noon.AddDays(-11), "newest visible line"));
        for (var task = 0; task < 5; task++) AddTask(7, (Noon.AddDays(-20), "same instant"));
        AddTask(3, [.. Enumerable.Range(0, 230).Select(line => (Noon.AddDays(-9).AddSeconds(line / 2), "line " + line))]);
        await db.SaveChangesAsync(ct);
        // The context dates every new line with the clock: the instants of this seed are written by an update.
        foreach (var (line, at) in written) line.Timestamp = at;
        await db.SaveChangesAsync(ct);
        Assert.Equal(Noon.AddSeconds(2), await db.TaskLogs.MaxAsync(log => log.Timestamp, ct));
    }

    /// <summary>Runs the query with table scans and sorts priced out, then says how many times the index served.</summary>
    private async Task<long> ScansOfAsync<T>(string index, Func<AppDbContext, IQueryable<T>> query, CancellationToken ct)
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(ConnectionString + ";Options=-c enable_seqscan=off -c enable_sort=off").Options);
        await db.Database.OpenConnectionAsync(ct);
        await query(db).ToListAsync(ct);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        await using (var flush = new NpgsqlCommand("SELECT pg_stat_force_next_flush()", connection)) await flush.ExecuteNonQueryAsync(ct);
        await using var read = new NpgsqlCommand("SELECT idx_scan FROM pg_stat_user_indexes WHERE indexrelname = @index", connection);
        read.Parameters.AddWithValue("index", index);
        return (long)(await read.ExecuteScalarAsync(ct))!;
    }
}
