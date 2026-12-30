// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Projects;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.Auth;
using Aetheus.Shared.Components.Organizations;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.Tests.Projects;

/// <summary>Which object carries the rights of each kind a page can ask about (ORG25-1).</summary>
public sealed class OrganizationOwnerRepositoryTests
{
    private const int Row = 41;
    private const int ProjectRow = 7;
    private const int ServerRow = 8;
    private const int PipelineRow = 9;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(OrganizationOwnedKind.Project, ResourceType.Project)]
    [InlineData(OrganizationOwnedKind.Server, ResourceType.Server)]
    [InlineData(OrganizationOwnedKind.Pipeline, ResourceType.Pipeline)]
    [InlineData(OrganizationOwnedKind.PipelineTemplate, ResourceType.PipelineTemplate)]
    [InlineData(OrganizationOwnedKind.Environment, ResourceType.Environment)]
    [InlineData(OrganizationOwnedKind.Release, ResourceType.Release)]
    [InlineData(OrganizationOwnedKind.Vault, ResourceType.Vault)]
    [InlineData(OrganizationOwnedKind.VariableLibrary, ResourceType.VariableLibrary)]
    public async Task AnObjectWithItsOwnRights_IsItself(OrganizationOwnedKind kind, ResourceType type)
    {
        await using var db = CreateDb();

        Assert.Equal(new OwnedResource(type, Row), await FindAsync(db, kind, Row));
    }

    [Theory]
    [InlineData(OrganizationOwnedKind.PipelineRun, ResourceType.Pipeline, PipelineRow)]
    [InlineData(OrganizationOwnedKind.Artifact, ResourceType.Pipeline, PipelineRow)]
    [InlineData(OrganizationOwnedKind.GitRepository, ResourceType.Project, ProjectRow)]
    [InlineData(OrganizationOwnedKind.GitCommit, ResourceType.Project, ProjectRow)]
    [InlineData(OrganizationOwnedKind.GitBranch, ResourceType.Project, ProjectRow)]
    [InlineData(OrganizationOwnedKind.AnalysisFinding, ResourceType.Project, ProjectRow)]
    [InlineData(OrganizationOwnedKind.AiTask, ResourceType.Project, ProjectRow)]
    [InlineData(OrganizationOwnedKind.Alert, ResourceType.Server, ServerRow)]
    public async Task AnObjectHeldByAnother_HasTheRightsOfItsHolder(OrganizationOwnedKind kind, ResourceType type, int holder)
    {
        await using var db = CreateDb();
        db.PipelineRuns.Add(new PipelineRun { Id = Row, PipelineId = PipelineRow });
        db.PipelineArtifacts.Add(new PipelineArtifact { Id = Row, PipelineId = PipelineRow });
        db.GitConnections.Add(new GitConnection { Id = Row, ProjectId = ProjectRow });
        db.GitCommits.Add(new GitCommit { Id = Row, ProjectId = ProjectRow });
        db.GitBranches.Add(new GitBranch { Id = Row, ProjectId = ProjectRow });
        db.AnalysisFindings.Add(new AnalysisFinding { Id = Row, ProjectId = ProjectRow });
        db.AiTaskDefinitions.Add(new AiTaskDefinition { Id = Row, ProjectId = ProjectRow });
        db.AlertOccurrences.Add(new AlertOccurrence { Id = Row, ServerId = ServerRow });
        await db.SaveChangesAsync(Ct);

        Assert.Equal(new OwnedResource(type, holder), await FindAsync(db, kind, Row));
        Assert.Null(await FindAsync(db, kind, Row + 1));
    }

    [Fact]
    public async Task AnAiTaskOfAServer_HasTheRightsOfTheServer_AndOneOfNothing_HasNone()
    {
        await using var db = CreateDb();
        db.AiTaskDefinitions.Add(new AiTaskDefinition { Id = Row, ServerId = ServerRow });
        db.AiTaskDefinitions.Add(new AiTaskDefinition { Id = Row + 1 });
        await db.SaveChangesAsync(Ct);

        Assert.Equal(new OwnedResource(ResourceType.Server, ServerRow), await FindAsync(db, OrganizationOwnedKind.AiTask, Row));
        Assert.Null(await FindAsync(db, OrganizationOwnedKind.AiTask, Row + 1));
    }

    [Theory]
    [InlineData(OrganizationOwnedKind.Project, 0L)]
    [InlineData(OrganizationOwnedKind.Project, -1L)]
    [InlineData(OrganizationOwnedKind.Project, int.MaxValue + 1L)]
    [InlineData((OrganizationOwnedKind)999, 41L)]
    public async Task AnIdOrAKindThatNamesNothing_HasNoHolder(OrganizationOwnedKind kind, long id)
    {
        await using var db = CreateDb();

        Assert.Null(await FindAsync(db, kind, id));
    }

    // Finding the holder asks nothing about permissions.
    private static Task<OwnedResource?> FindAsync(AppDbContext db, OrganizationOwnedKind kind, long id) =>
        new OrganizationOwnerRepository(db, null!).FindResourceAsync(kind, id, Ct);

    private static AppDbContext CreateDb() => new(
        new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"owner-{Guid.NewGuid():N}").Options);
}
