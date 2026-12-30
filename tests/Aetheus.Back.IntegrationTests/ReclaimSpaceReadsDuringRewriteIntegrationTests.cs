// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Aetheus.Back.Components.Projects;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// D22-S4 on the real host and PostgreSQL: a rewrite holds a table in ACCESS EXCLUSIVE for minutes. The pages that are
/// reloaded every 30 s answer at once with what is known, nothing is logged as an error, a rewrite never starts under a
/// report being computed (on another backend too), and a broken queue recovers by itself.
/// </summary>
public sealed class ReclaimSpaceReadsDuringRewriteIntegrationTests(PostgresFixture fixture) : RelationalTestBase(fixture)
{
    /// <summary>Well under the 30 s command timeout a blocked query waits for.</summary>
    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WhileATableIsRewritten_TheReportServesTheKeptFigures_QuicklyAndWithoutAnError()
    {
        await ResetAndMigrateAsync();
        await using var noWorker = await HoldAsync(LockWorkerLease);
        await using var factory = NewHost();
        using var client = await SignInAsync(factory);
        await SeedSamplesAsync();
        using var fresh = await GetJsonAsync(client, "/api/data-storage/projects");

        await StoreQueueAsync(QueuedTask("AnalysisMetrics", "Running"));
        var mark = factory.Warnings.Mark();
        await using var rewrite = await HoldAsync(LockAnalysisMetrics, LockMetricSamples);

        using var during = await GetJsonAsync(client, "/api/data-storage/projects");
        using var summary = await GetJsonAsync(client, "/api/appmonitoring/summary");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var sweep = await scope.ServiceProvider.GetRequiredService<IProjectStorageBudgetService>().EnforceAsync(Ct)
                .WaitAsync(Quick, Ct);
            Assert.Equal(0, sweep.Rows);
        }

        Assert.True(during.RootElement.GetProperty("rewriteRunning").GetBoolean());
        Assert.Equal(fresh.RootElement.GetProperty("computedAt").GetString(), during.RootElement.GetProperty("computedAt").GetString());
        Assert.NotEqual(0, during.RootElement.GetProperty("projects").GetArrayLength());
        Assert.Equal(fresh.RootElement.GetProperty("projects").GetRawText(), during.RootElement.GetProperty("projects").GetRawText());
        Assert.Equal(JsonValueKind.Null, summary.RootElement.GetProperty("telemetryStorageBytes").ValueKind);
        AssertNoError(factory, mark);
    }

    [Fact]
    public async Task WhileATableIsRewritten_AfterARestart_TheFiguresAreSaidUnavailable_WithoutAnError()
    {
        await ResetAndMigrateAsync();
        await using var noWorker = await HoldAsync(LockWorkerLease);
        await using var factory = NewHost();
        using var client = await SignInAsync(factory);
        await SeedSamplesAsync();
        await StoreQueueAsync(QueuedTask("AppMetricSamples", "Running"));
        var mark = factory.Warnings.Mark();
        await using var rewrite = await HoldAsync(LockMetricSamples);

        using var report = await GetJsonAsync(client, "/api/data-storage/projects");

        Assert.True(report.RootElement.GetProperty("rewriteRunning").GetBoolean());
        Assert.Equal(JsonValueKind.Null, report.RootElement.GetProperty("computedAt").ValueKind);
        Assert.Equal(0, report.RootElement.GetProperty("projects").GetArrayLength());
        AssertNoError(factory, mark);
    }

    [Fact]
    public async Task ARewriteAskedWhileAReportIsComputedOnTheOtherBackend_StartsOnlyAfterIt()
    {
        await ResetAndMigrateAsync();
        await using var noWorker = await HoldAsync(LockWorkerLease);
        await using var blue = NewHost();
        await using var green = NewHost();
        using var client = await SignInAsync(blue);
        _ = green.Services;
        await SeedSamplesAsync();
        await StoreQueueAsync(QueuedTask("AppMetricSamples", "Waiting"));
        var mark = blue.Warnings.Mark();

        Task<JsonDocument> report;
        Task<bool> run;
        await using var scope = green.Services.CreateAsyncScope();
        // The last table the report counts: it is parked there, after it read AppMetricSamples.
        await using (var block = await HoldAsync(LockAnalysisComponents))
        {
            report = GetJsonAsync(client, "/api/data-storage/projects", Timeout.InfiniteTimeSpan);
            await WaitForABlockedReaderAsync("\"AnalysisComponents\"");
            run = scope.ServiceProvider.GetRequiredService<IReclaimSpaceRunner>().RunNextAsync(Ct);
            await Task.Delay(TimeSpan.FromSeconds(2), Ct);

            Assert.Equal("Waiting", await ReadStateAsync("AppMetricSamples"));
        }

        using var answered = await report;
        Assert.False(answered.RootElement.GetProperty("rewriteRunning").GetBoolean());
        Assert.True(await run);
        Assert.Equal("Succeeded", await ReadStateAsync("AppMetricSamples"));
        AssertNoError(blue, mark);
    }

    [Fact]
    public async Task ABrokenQueue_RecoversByItself()
    {
        await ResetAndMigrateAsync();
        await using var factory = NewHost();
        using var client = await SignInAsync(factory);

        await StoreQueueAsync("{not json");
        var mark = factory.Warnings.Mark();
        using (var status = await GetJsonAsync(client, "/api/data-storage/reclaim"))
            Assert.Equal(0, status.RootElement.GetProperty("tasks").GetArrayLength());
        using (var report = await GetJsonAsync(client, "/api/data-storage/projects"))
            Assert.False(report.RootElement.GetProperty("rewriteRunning").GetBoolean());
        // Said once, not at every read.
        Assert.Single(factory.Warnings.Since(mark), line => line.Contains("space reclaim queue was unreadable", StringComparison.Ordinal));

        await StoreQueueAsync($"[{QueuedTask("zz-gone", "Waiting")[1..^1]},{QueuedTask("AppLogEntries", "Waiting")[1..^1]}]");
        var waited = Stopwatch.StartNew();
        while (await ReadStateAsync("AppLogEntries") != "Succeeded")
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(40), "The task behind the unknown table never ran.");
            await Task.Delay(TimeSpan.FromMilliseconds(500), Ct);
        }

        Assert.Equal("Failed", await ReadStateAsync("zz-gone"));
    }

    private AetheusWebApplicationFactory NewHost() => new(ConnectionString, resetSchema: false);

    private static async Task<HttpClient> SignInAsync(AetheusWebApplicationFactory factory)
    {
        var client = factory.CreateClient();
        IntegrationAuth.SetBearer(client, await IntegrationAuth.LoginAsAdminAsync(client, Ct));
        return client;
    }

    private static async Task<JsonDocument> GetJsonAsync(HttpClient client, string route, TimeSpan? atMost = null)
    {
        using var response = await client.GetAsync(route, Ct).WaitAsync(atMost ?? Quick, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
    }

    private static void AssertNoError(AetheusWebApplicationFactory factory, int mark) =>
        Assert.DoesNotContain(factory.Warnings.Since(mark), line =>
            line.StartsWith("Error", StringComparison.Ordinal) || line.StartsWith("Critical", StringComparison.Ordinal));

    private const string LockMetricSamples = "LOCK TABLE \"AppMetricSamples\" IN ACCESS EXCLUSIVE MODE";
    private const string LockAnalysisMetrics = "LOCK TABLE \"AnalysisMetrics\" IN ACCESS EXCLUSIVE MODE";
    private const string LockAnalysisComponents = "LOCK TABLE \"AnalysisComponents\" IN ACCESS EXCLUSIVE MODE";
    private const string LockWorkerLease =
        "SELECT pg_advisory_xact_lock(hashtextextended('" + ReclaimSpaceQueueWorker.LeaseName + "', 0))";

    /// <summary>Runs the statements in a transaction left open: their locks last until the context is disposed (the
    /// transaction rolls back). A table statement is what a VACUUM FULL holds; the worker lease keeps the hosts' worker
    /// from leading, so a test drives the queue itself.</summary>
    private async Task<AppDbContext> HoldAsync(params string[] statements)
    {
        var db = NewContext();
        await db.Database.BeginTransactionAsync(Ct);
        foreach (var statement in statements)
            await db.Database.ExecuteSqlRawAsync(statement, Ct);
        return db;
    }

    private async Task WaitForABlockedReaderAsync(string relation)
    {
        await using var db = NewContext();
        var waited = Stopwatch.StartNew();
        while ((await db.Database
                   .SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pg_locks WHERE NOT granted AND relation = to_regclass({relation})")
                   .ToListAsync(Ct))[0] == 0)
        {
            Assert.True(waited.Elapsed < Quick, $"Nothing ever waited for {relation}.");
            await Task.Delay(TimeSpan.FromMilliseconds(50), Ct);
        }
    }

    private static string QueuedTask(string table, string state) => JsonSerializer.Serialize(new[]
    {
        new
        {
            id = Guid.NewGuid(),
            table,
            requestedBy = "admin",
            requestedAt = DateTime.UtcNow,
            startedAt = state == "Running" ? DateTime.UtcNow : (DateTime?)null,
            state
        }
    });

    private async Task StoreQueueAsync(string value)
    {
        await using var db = NewContext();
        var row = await db.AppSettings.FirstOrDefaultAsync(setting => setting.Key == ReclaimSpaceRepository.TasksKey, Ct);
        if (row is null) db.AppSettings.Add(row = new AppSetting { Key = ReclaimSpaceRepository.TasksKey });
        row.Value = value;
        row.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(Ct);
    }

    private async Task<string?> ReadStateAsync(string table)
    {
        await using var db = NewContext();
        var value = await db.AppSettings.Where(setting => setting.Key == ReclaimSpaceRepository.TasksKey)
            .Select(setting => setting.Value).FirstAsync(Ct);
        using var queue = JsonDocument.Parse(value);
        return queue.RootElement.EnumerateArray().Single(task => task.GetProperty("table").GetString() == table)
            .GetProperty("state").GetString();
    }

    private async Task SeedSamplesAsync()
    {
        await using var db = NewContext();
        var organization = new Organization { Name = "zz-reclaim", Slug = $"zz-reclaim-{Guid.NewGuid():N}" };
        var project = new Project { Name = "zz-reclaim", Organization = organization };
        var app = new MonitoredApp { Project = project, Name = "zz-reclaim" };
        db.MonitoredApps.Add(app);
        await db.SaveChangesAsync(Ct);
        db.AppMetricSamples.AddRange(Enumerable.Range(1, 200).Select(index => new AppMetricSample
        {
            MonitoredAppId = app.Id,
            MetricName = "cpu",
            Timestamp = DateTime.UtcNow.AddSeconds(-index),
            Value = index
        }));
        await db.SaveChangesAsync(Ct);
    }
}
