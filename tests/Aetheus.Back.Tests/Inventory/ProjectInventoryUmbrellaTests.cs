// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Inventory;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.Tests.Inventory;

/// <summary>A29-8: what a project that runs nowhere would ship is the latest run of its umbrella, which is named
/// <c>-candidate</c>, or <c>-validation</c> for what is never put online; a project may have both.</summary>
public sealed class ProjectInventoryUmbrellaTests : IDisposable
{
    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    public ProjectInventoryUmbrellaTests() => _db.Projects.Add(new Project { Id = 1, Name = "LE-Blazor", OrganizationId = 1 });

    public void Dispose() => _db.Dispose();

    private void Pipeline(int id, string name, string? template) =>
        _db.Pipelines.Add(new Pipeline { Id = id, Name = name, ProjectId = 1, TemplateReferenceName = template });

    private void Run(int id, int pipelineId, string commit) =>
        _db.PipelineRuns.Add(new PipelineRun { Id = id, PipelineId = pipelineId, CommitHash = commit });

    private async Task<string?> ReadAsync()
    {
        await _db.SaveChangesAsync(Ct);
        return (await new ProjectInventoryRepository(_db).GetTargetAsync(1, Ct))!.CandidateCommit;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("application-candidate")]
    public async Task AValidationAlone_IsRead(string? template)
    {
        Pipeline(10, "kit-validation", template);
        Run(100, 10, "aaaaaaa");

        Assert.Equal("aaaaaaa", await ReadAsync());
    }

    [Theory]
    [InlineData(10, 11)]
    [InlineData(11, 10)]
    public async Task WithBoth_TheLatestRunOfEitherIsRead_WhicheverWasCreatedFirst(int validationId, int candidateId)
    {
        Pipeline(validationId, "le-blazor-package-validation", "application-candidate");
        Pipeline(candidateId, "le-blazor-showcase-candidate", "application-candidate");
        Run(100, candidateId, "ccccccc");
        Run(101, validationId, "vvvvvvv");

        Assert.Equal("vvvvvvv", await ReadAsync());
    }

    [Fact]
    public async Task AValidationNeverRunYet_DoesNotHideTheCandidate()
    {
        Pipeline(10, "le-blazor-package-validation", "application-candidate");
        Pipeline(11, "le-blazor-showcase-candidate", "application-candidate");
        Run(100, 11, "ccccccc");

        Assert.Equal("ccccccc", await ReadAsync());
    }
}
