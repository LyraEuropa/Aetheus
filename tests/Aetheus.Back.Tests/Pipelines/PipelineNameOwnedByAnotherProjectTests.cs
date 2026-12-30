// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Organizations;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// Recette R-20, on the real repository query (EF InMemory): a pushed name belongs to another project only when the
/// pushed project has no pipeline of that name and another project of the same organization has one. Pipelines of
/// other organizations, and pipelines scoped to an environment or a project server only, are never counted. What it
/// does not prove is the PostgreSQL translation of the query (a correlated EXISTS on the projects).
/// </summary>
public sealed class PipelineNameOwnedByAnotherProjectTests : IDisposable
{
    private readonly AppDbContext _db = new(
        new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly PipelineService _sut;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public PipelineNameOwnedByAnotherProjectTests()
    {
        var repository = new PipelineRepository(
            _db, TimeProvider.System, NullLogger<PipelineRepository>.Instance,
            Substitute.For<IPipelineTaskLifecycle>(), Substitute.For<IPipelineRunLineageReader>());
        _sut = new PipelineService(
            repository, Substitute.For<IPipelineGitService>(), Substitute.For<IAuditService>(),
            NullLogger<PipelineService>.Instance, Substitute.For<IEntityChangeNotifier>(),
            Substitute.For<IHttpContextAccessor>(), TimeProvider.System,
            new PipelineTemplateResolver(repository), Substitute.For<IOrganizationRepository>(),
            Substitute.For<IPipelineDeletionGuardRepository>());
    }

    public void Dispose() => _db.Dispose();

    /// <summary>Projects 1 and 2 are in organization 10, project 3 in organization 20.</summary>
    private async Task SeedAsync(params Pipeline[] pipelines)
    {
        _db.Projects.AddRange(
            new Project { Id = 1, Name = "atlas", OrganizationId = 10 },
            new Project { Id = 2, Name = "atlas-test", OrganizationId = 10 },
            new Project { Id = 3, Name = "other-tenant", OrganizationId = 20 });
        _db.Pipelines.AddRange(pipelines);
        await _db.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task ANameOfAnotherProjectOnly_IsOwnedByAnotherProject()
    {
        await SeedAsync(new Pipeline { Name = "atlas-nightly", YamlDefinition = "stages: []", ProjectId = 1 });

        Assert.True(await _sut.IsPipelineNameOwnedByAnotherProjectAsync("atlas-nightly", 2, Ct));
    }

    [Fact]
    public async Task ANameThePushedProjectHasToo_IsNotOwnedByAnotherProject()
    {
        await SeedAsync(
            new Pipeline { Name = "build", YamlDefinition = "stages: []", ProjectId = 1 },
            new Pipeline { Name = "build", YamlDefinition = "stages: []", ProjectId = 2 });

        Assert.False(await _sut.IsPipelineNameOwnedByAnotherProjectAsync("build", 2, Ct));
    }

    /// <summary>Multi-tenant isolation: another organization's pipeline neither blocks this project's first creation of
    /// the name nor reveals that it exists.</summary>
    [Fact]
    public async Task ANameOfAProjectOfAnotherOrganization_IsNotOwnedByAnotherProject()
    {
        await SeedAsync(new Pipeline { Name = "atlas-nightly", YamlDefinition = "stages: []", ProjectId = 3 });

        Assert.False(await _sut.IsPipelineNameOwnedByAnotherProjectAsync("atlas-nightly", 2, Ct));
    }

    [Fact]
    public async Task AnUnknownName_OrOneScopedToAnEnvironmentOnly_IsNotOwnedByAnotherProject()
    {
        await SeedAsync(new Pipeline { Name = "env-only", YamlDefinition = "stages: []", EnvironmentId = 5 });

        Assert.False(await _sut.IsPipelineNameOwnedByAnotherProjectAsync("brand-new", 2, Ct));
        Assert.False(await _sut.IsPipelineNameOwnedByAnotherProjectAsync("env-only", 2, Ct));
    }
}
