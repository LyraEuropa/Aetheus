// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Projects;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.IntegrationTests;

/// <summary>PostgreSQL reclamation must reduce physical table size after purging, wait while a pipeline runs, and
/// keep its queue in the database through the real lock.</summary>
public sealed class ReclaimSpaceIntegrationTests(PostgresFixture fixture) : RelationalTestBase(fixture)
{
    [Fact]
    public async Task AfterAPurge_ReclaimingTheSpace_ShrinksTheTable()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        var appId = await SeedSamplesAsync(20_000, ct);
        await using (var db = NewContext())
            await db.AppMetricSamples.Where(sample => sample.MonitoredAppId == appId && sample.Value > 100).ExecuteDeleteAsync(ct);

        await using (var db = NewContext())
            await Service(db).RequestAsync("AppMetricSamples", "admin", ct);
        // A new context, as after a restart: the request is read back from the database.
        await using (var db = NewContext())
            Assert.True(await Runner(db).RunNextAsync(ct));

        await using var check = NewContext();
        var result = Assert.Single(await new ReclaimSpaceRepository(check).GetTasksAsync(ct));
        Assert.True(result.State == ReclaimSpaceState.Succeeded, result.Error);
        Assert.True(result.BytesAfter < result.BytesBefore, $"{result.BytesBefore} bytes before, {result.BytesAfter} after");
        Assert.Equal(100, await check.AppMetricSamples.CountAsync(ct));
        Assert.Equal(5, (await Service(check).GetStatusAsync(ct)).Tables.Count);
    }

    [Fact]
    public async Task TwoRequestsAtOnce_AreBothKept_AndWaitWhileAPipelineRuns()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        int runId;
        await using (var db = NewContext())
        {
            var organization = new Organization { Name = "Busy", Slug = $"busy-{Guid.NewGuid():N}" };
            db.Organizations.Add(organization);
            await db.SaveChangesAsync(ct);
            var project = new Project { Name = "Busy", OrganizationId = organization.Id };
            db.Projects.Add(project);
            await db.SaveChangesAsync(ct);
            var pipeline = new Pipeline { Name = "ci", ProjectId = project.Id, YamlDefinition = "name: ci\ntrigger: manual\nstages: []" };
            db.Pipelines.Add(pipeline);
            await db.SaveChangesAsync(ct);
            var run = new PipelineRun { PipelineId = pipeline.Id, Status = PipelineStatus.Running, StartedAt = DateTime.UtcNow };
            db.PipelineRuns.Add(run);
            await db.SaveChangesAsync(ct);
            runId = run.Id;
        }

        await using (var first = NewContext())
        await using (var second = NewContext())
        {
            await Task.WhenAll(
                Service(first).RequestAsync("AnalysisMetrics", "admin", ct),
                Service(second).RequestAsync("AppLogEntries", "admin", ct));
        }

        await using (var db = NewContext())
        {
            Assert.Equal(2, (await new ReclaimSpaceRepository(db).GetTasksAsync(ct)).Count);
            Assert.False(await Runner(db).RunNextAsync(ct));
            await db.PipelineRuns.Where(run => run.Id == runId)
                .ExecuteUpdateAsync(update => update.SetProperty(run => run.Status, PipelineStatus.Success), ct);
        }

        await using var context = NewContext();
        var runner = Runner(context);
        Assert.True(await runner.RunNextAsync(ct));
        Assert.True(await runner.RunNextAsync(ct));
        Assert.False(await runner.RunNextAsync(ct));
        Assert.All(await new ReclaimSpaceRepository(context).GetTasksAsync(ct),
            task => Assert.Equal(ReclaimSpaceState.Succeeded, task.State));
    }

    private PostgresLeaderLease Lease() => new(
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Default"] = ConnectionString })
            .Build(),
        NullLogger<PostgresLeaderLease>.Instance);

    private ReclaimSpaceQueue Queue(ReclaimSpaceRepository repository) => new(repository, Lease(), TimeProvider.System,
        Substitute.For<IAuditService>(), NullLogger<ReclaimSpaceQueue>.Instance);

    private ReclaimSpaceService Service(Aetheus.Back.Data.AppDbContext db)
    {
        var repository = new ReclaimSpaceRepository(db);
        return new ReclaimSpaceService(repository, Queue(repository), new ReclaimSpaceSignal(), Substitute.For<IAuditService>(), TimeProvider.System);
    }

    private ReclaimSpaceRunner Runner(Aetheus.Back.Data.AppDbContext db)
    {
        var repository = new ReclaimSpaceRepository(db);
        return new ReclaimSpaceRunner(repository, Queue(repository), Substitute.For<IAuditService>(), TimeProvider.System,
            new PurgedTablesGate(Queue(repository), Lease(), new PurgedTablesTurn()), NullLogger<ReclaimSpaceRunner>.Instance);
    }

    private async Task<int> SeedSamplesAsync(int count, CancellationToken ct)
    {
        await using var db = NewContext();
        var organization = new Organization { Name = "Reclaim", Slug = $"reclaim-{Guid.NewGuid():N}" };
        db.Organizations.Add(organization);
        await db.SaveChangesAsync(ct);
        var project = new Project { Name = "Reclaim", OrganizationId = organization.Id };
        db.Projects.Add(project);
        await db.SaveChangesAsync(ct);
        var app = new MonitoredApp { ProjectId = project.Id, Name = "reclaim" };
        db.MonitoredApps.Add(app);
        await db.SaveChangesAsync(ct);
        db.AppMetricSamples.AddRange(Enumerable.Range(1, count).Select(index => new AppMetricSample
        {
            MonitoredAppId = app.Id,
            MetricName = "cpu",
            Timestamp = DateTime.UtcNow.AddSeconds(-index),
            Value = index,
            AttributesJson = "{\"route\":\"/api/some/long/route/to/fill/the/page\"}"
        }));
        await db.SaveChangesAsync(ct);
        return app.Id;
    }
}
