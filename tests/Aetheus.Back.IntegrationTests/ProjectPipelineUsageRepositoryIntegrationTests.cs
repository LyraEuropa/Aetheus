// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>The pipelines and the runs that count as a project's, whoever owns the pipeline: the project, one of its
/// environments or one of its servers.</summary>
public sealed class ProjectPipelineUsageRepositoryIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task PipelinesAndRuns_OfTheProjectItsEnvironmentsAndItsServers_AndOfNoOtherProject()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "usage");
        var other = await RbacAuditSeed.SeedTenantAsync(factory.Services, "usage-other");
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var repository = scope.ServiceProvider.GetRequiredService<IProjectPipelineUsageRepository>();
        var environment = new Data.Entities.Environment { Name = "zz-usage", ProjectId = tenant.ProjectId };
        db.Environments.Add(environment);
        await db.SaveChangesAsync(ct);
        var ofServer = new Pipeline { Name = "zz-of-server", ProjectServerId = tenant.ProjectServerId, YamlDefinition = "name: a" };
        db.Pipelines.AddRange(new Pipeline { Name = "zz-of-environment", EnvironmentId = environment.Id, YamlDefinition = "name: b" }, ofServer);
        await db.SaveChangesAsync(ct);

        var rows = await repository.GetPipelinesAsync(tenant.ProjectId, ct);

        Assert.Equal(3, rows.Count);
        Assert.All(rows, row => Assert.True(row.BuildsRepository));
        Assert.Contains(rows, row => row.Id == tenant.PipelineId && row.ReadsRepository);
        Assert.Contains(rows, row => row.Name == "zz-of-environment" && !row.ReadsRepository);
        Assert.Contains(rows, row => row.Name == "zz-of-server" && !row.ReadsRepository);

        db.PipelineRuns.AddRange(
            new PipelineRun { PipelineId = ofServer.Id, Status = PipelineStatus.Failed },
            new PipelineRun { PipelineId = other.PipelineId, Status = PipelineStatus.Running });
        await db.SaveChangesAsync(ct);
        Assert.False(await repository.HasUnfinishedRunAsync(tenant.ProjectId, ct));

        db.PipelineRuns.Add(new PipelineRun { PipelineId = ofServer.Id, Status = PipelineStatus.Running, BuildNumber = 2 });
        await db.SaveChangesAsync(ct);
        Assert.True(await repository.HasUnfinishedRunAsync(tenant.ProjectId, ct));
    }
}
