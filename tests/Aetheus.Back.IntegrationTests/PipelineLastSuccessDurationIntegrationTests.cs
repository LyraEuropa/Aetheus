// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.IntegrationTests;

/// <summary>The batch duration of the planner (user decision 2026-11-27: the latest successful run, no average) runs in a fixed
/// number of PostgreSQL queries for the whole batch.</summary>
public sealed class PipelineLastSuccessDurationIntegrationTests(PostgresFixture fixture)
    : RelationalTestBase(fixture)
{
    private static readonly DateTime Origin = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task GetLastSuccessMinutesAsync_BatchOfPipelines_AnswersEachOneFromAFixedNumberOfQueries()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        int neverRan, three, nightly, failedOnly, mixed;
        await using (var seed = NewContext())
        {
            var organization = new Organization { Name = $"org-{Guid.NewGuid():N}", Slug = $"s{Guid.NewGuid():N}"[..12] };
            seed.Organizations.Add(organization);
            await seed.SaveChangesAsync(ct);
            var project = new Project { Name = "LastSuccess", OrganizationId = organization.Id };
            seed.Projects.Add(project);
            await seed.SaveChangesAsync(ct);
            var pipelines = new[] { "never", "three", "nightly", "failed", "mixed" }
                .Select(name => new Pipeline { ProjectId = project.Id, Name = name, YamlDefinition = $"name: {name}\nstages: []" })
                .ToArray();
            seed.Pipelines.AddRange(pipelines);
            await seed.SaveChangesAsync(ct);
            (neverRan, three, nightly, failedOnly, mixed) = (pipelines[0].Id, pipelines[1].Id, pipelines[2].Id, pipelines[3].Id, pipelines[4].Id);

            // Three runs of 10, 20 and 60 minutes, oldest first: the latest, 60.
            AddRuns(seed, three, PipelineStatus.Success, [10, 20, 60], firstDay: 1);
            // The ats-nightly case: 145, 88, 267 then 42 minutes; their average (136) is no longer what is read.
            AddRuns(seed, nightly, PipelineStatus.Success, [145, 88, 267, 42], firstDay: 1);
            AddRuns(seed, failedOnly, PipelineStatus.Failed, [90, 90], firstDay: 1);
            // Two successes of 40 minutes, then a failure and a cancellation of 600 minutes that are no success.
            AddRuns(seed, mixed, PipelineStatus.Success, [40, 40], firstDay: 1);
            AddRuns(seed, mixed, PipelineStatus.Failed, [600], firstDay: 10);
            AddRuns(seed, mixed, PipelineStatus.Cancelled, [600], firstDay: 11);
            await seed.SaveChangesAsync(ct);
        }

        await using var db = NewContext();
        using var counter = new SqlCommandCounter();
        var measure = await counter.MeasureAsync(() =>
            new PipelineScheduleRepository(db).GetLastSuccessMinutesAsync([neverRan, three, nightly, failedOnly, mixed], ct));

        // R-38 reads each run's steps: two commands (the latest successful run of each pipeline, then those runs' steps) for the
        // whole batch of five pipelines, never one per pipeline.
        Assert.Equal(2, measure.Commands);
        Assert.Equal(3, measure.Result.Count);
        Assert.False(measure.Result.ContainsKey(neverRan));
        Assert.False(measure.Result.ContainsKey(failedOnly));
        Assert.Equal(60, measure.Result[three]);
        Assert.Equal(42, measure.Result[nightly]);
        Assert.Equal(40, measure.Result[mixed]);
    }

    private static void AddRuns(AppDbContext db, int pipelineId, PipelineStatus status, int[] minutes, int firstDay)
    {
        for (var i = 0; i < minutes.Length; i++)
        {
            var start = Origin.AddDays(firstDay + i);
            db.PipelineRuns.Add(new PipelineRun
            {
                PipelineId = pipelineId,
                Status = status,
                StartedAt = start,
                CompletedAt = start.AddMinutes(minutes[i])
            });
        }
    }
}
