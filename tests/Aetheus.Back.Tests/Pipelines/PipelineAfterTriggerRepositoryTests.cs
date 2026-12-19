// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>Recette R-40: every query of the <c>after:</c> trigger is bounded by an organization, so a pipeline of another
/// organization reads exactly as a pipeline that does not exist.</summary>
public sealed class PipelineAfterTriggerRepositoryTests : IDisposable
{
    private readonly AppDbContext _db = new(
        new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<PipelineAfterTriggerRepository> SeedAsync()
    {
        _db.Projects.AddRange(
            new Project { Id = 1, Name = "Atlas", OrganizationId = 1 },
            new Project { Id = 2, Name = "Astranya", OrganizationId = 1 },
            new Project { Id = 3, Name = "Foreign", OrganizationId = 2 });
        _db.Pipelines.AddRange(
            new Pipeline { Id = 10, Name = "nightly", ProjectId = 1, TriggerType = PipelineTriggerType.Schedule, YamlDefinition = "a" },
            new Pipeline { Id = 20, Name = "after-atlas", ProjectId = 2, TriggerType = PipelineTriggerType.Downstream, YamlDefinition = "b" },
            new Pipeline { Id = 21, Name = "imported", ProjectId = 2, TriggerType = PipelineTriggerType.Downstream, YamlDefinition = "c", ExternalImportCommit = "abc" },
            new Pipeline { Id = 30, Name = "nightly", ProjectId = 3, TriggerType = PipelineTriggerType.Downstream, YamlDefinition = "d" });
        _db.PipelineRuns.AddRange(
            new PipelineRun { Id = 100, PipelineId = 10, Status = PipelineStatus.Success },
            new PipelineRun { Id = 300, PipelineId = 30, Status = PipelineStatus.Success });
        await _db.SaveChangesAsync(Ct);
        return new PipelineAfterTriggerRepository(_db);
    }

    [Fact]
    public async Task TheFollowers_AreTheAfterPipelinesOfThatOrganizationOnly_ImportedOnesExcepted()
    {
        var repository = await SeedAsync();

        var followers = await repository.GetFollowersAsync(1, Ct);

        Assert.Equal([(20, "Astranya")], followers.Select(f => (f.PipelineId, f.ProjectName)));
        Assert.Equal([30], (await repository.GetFollowersAsync(2, Ct)).Select(f => f.PipelineId));
    }

    [Fact]
    public async Task APipelineOfAnotherOrganization_IsNeverFound()
    {
        var repository = await SeedAsync();

        Assert.Equal(10, (await repository.FindInOrganizationAsync(1, "Atlas", "nightly", Ct))?.PipelineId);
        Assert.Null(await repository.FindInOrganizationAsync(1, "Foreign", "nightly", Ct));
        Assert.Null(await repository.FindInOrganizationAsync(2, "Atlas", "nightly", Ct));
        Assert.Equal(10, (await repository.GetInOrganizationAsync(1, 10, Ct))?.PipelineId);
        Assert.Null(await repository.GetInOrganizationAsync(1, 30, Ct));
        Assert.Null(await repository.GetInOrganizationAsync(2, 10, Ct));
    }

    [Fact]
    public async Task TheRunsPipeline_CarriesItsOrganization()
    {
        var repository = await SeedAsync();

        Assert.Equal(new PipelineAfterIdentity(10, "nightly", 1, "Atlas", 1), await repository.GetRunPipelineAsync(100, Ct));
        Assert.Equal(2, (await repository.GetRunPipelineAsync(300, Ct))?.OrganizationId);
        Assert.Null(await repository.GetRunPipelineAsync(404, Ct));
    }

    public void Dispose() => _db.Dispose();
}
