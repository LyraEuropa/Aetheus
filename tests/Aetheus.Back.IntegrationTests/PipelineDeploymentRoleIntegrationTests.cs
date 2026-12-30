// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>D21-27 through the real engine and PostgreSQL: a run saved and launched as a user does records on each of its
/// steps, once dispatched, whether it deploys. The claim holds the other runs from that record.</summary>
public sealed class PipelineDeploymentRoleIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALaunchedRun_RecordsWhichOfItsStepsDeploy(bool buildsFirst)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var client = factory.CreateClient();
        IntegrationAuth.SetBearer(client, await IntegrationAuth.LoginAsAdminAsync(client, Ct));
        var seeded = await PipelineLaunchScenario.SeedAsync(factory, client, followUp: false);
        var name = $"role-{Guid.NewGuid().ToString("N")[..8]}";
        var build = buildsFirst ? "  - name: Build\n    steps:\n      - name: Compile\n        shell: echo build\n" : string.Empty;
        var pipeline = await PipelineLaunchScenario.PostAsync<PipelineDto>(client, "/api/pipelines", new CreatePipelineRequest
        {
            Name = name,
            Description = "a run that deploys",
            ProjectId = seeded.ProjectId,
            SourceBranch = "main",
            YamlDefinition = $"name: {name}\ntrigger: manual\nstages:\n{build}"
                + "  - name: Ship\n    execution_role: deploy\n    steps:\n      - name: Ship\n        shell: echo ship\n"
        });

        int runId;
        await using (var scope = factory.Services.CreateAsyncScope())
            runId = Assert.IsType<PipelineRunDto>(
                await scope.ServiceProvider.GetRequiredService<IPipelineRunService>().TriggerRunAsync(pipeline.Id, ct: Ct)).Id;
        await factory.Services.GetRequiredService<IPipelineDeferredFirstDispatch>().WhenIdleAsync();
        await PipelineLaunchScenario.CompleteRunAsync(factory, runId);

        await using var read = factory.Services.CreateAsyncScope();
        var recorded = await read.ServiceProvider.GetRequiredService<AppDbContext>().PipelineStepRuns.AsNoTracking()
            .Where(step => step.PipelineRunId == runId)
            .ToDictionaryAsync(step => step.StageName, step => step.IsDeployment, Ct);
        Assert.True(recorded["Ship"]);
        Assert.Equal(!buildsFirst, recorded[PipelineRunHelpers.SystemPrepareStage]);
        Assert.False(recorded[PipelineRunHelpers.SystemCleanupStage]);
        if (buildsFirst)
            Assert.False(recorded["Build"]);
    }
}
