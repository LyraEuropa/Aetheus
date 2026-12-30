// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>The environment port (AUD-07, suite) answers what the environment lock gate and the
/// environment-check guard read, and the IPipelineRepository facade, which delegates to it, answers the
/// same.</summary>
public sealed class PipelineEnvironmentReaderTests : IDisposable
{
    private readonly AppDbContext _db = new(
        new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IPipelineRepository Facade() => new PipelineRepository(
        _db, TimeProvider.System, NullLogger<PipelineRepository>.Instance,
        new PipelineTaskLifecycleRepository(_db, TimeProvider.System), new PipelineRunLineageRepository(_db));

    private async Task SeedAsync()
    {
        _db.Projects.AddRange(new Project { Id = 1, Name = "app" }, new Project { Id = 2, Name = "other" });
        _db.Environments.AddRange(
            new Data.Entities.Environment { Id = 10, Name = "prod", ProjectId = 1 },
            new Data.Entities.Environment { Id = 11, Name = "prod", ProjectId = 2 },
            new Data.Entities.Environment { Id = 12, Name = "prod" },
            new Data.Entities.Environment { Id = 13, Name = "qa" });
        _db.EnvironmentChecks.AddRange(
            new EnvironmentCheck { Id = 100, EnvironmentId = 10, Name = "smoke" },
            new EnvironmentCheck { Id = 101, EnvironmentId = 10, Name = "health" },
            new EnvironmentCheck { Id = 102, EnvironmentId = 11, Name = "other" });
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task TheEnvironmentQueries_ReadTheProjectsOwnEnvironmentFirstAndItsChecksByName()
    {
        await SeedAsync();
        IPipelineEnvironmentReader port = new PipelineEnvironmentRepository(_db);

        var own = await port.FindEnvironmentByNameAsync("prod", 1, Ct);
        Assert.Equal(10, own?.Id);
        Assert.Equal(["health", "smoke"], own!.Checks.Select(check => check.Name).Order());
        Assert.Equal(12, (await port.FindEnvironmentByNameAsync("prod", 3, Ct))?.Id);
        Assert.Equal(12, (await port.FindEnvironmentByNameAsync("prod", null, Ct))?.Id);
        Assert.Equal(13, (await port.FindEnvironmentByNameAsync("qa", 1, Ct))?.Id);
        Assert.Null(await port.FindEnvironmentByNameAsync("staging", 1, Ct));

        Assert.Equal(["health", "smoke"], (await port.GetEnvironmentChecksAsync(10, Ct)).Select(check => check.Name));
        Assert.Empty(await port.GetEnvironmentChecksAsync(13, Ct));
    }

    [Fact]
    public async Task TheFacade_AnswersExactlyWhatThePortAnswers()
    {
        await SeedAsync();
        IPipelineEnvironmentReader port = new PipelineEnvironmentRepository(_db);
        IPipelineEnvironmentReader facade = Facade();

        foreach (var (name, projectId) in new (string, int?)[] { ("prod", 1), ("prod", 2), ("prod", null), ("qa", 1), ("staging", 1) })
        {
            Assert.Equal(
                (await port.FindEnvironmentByNameAsync(name, projectId, Ct))?.Id,
                (await facade.FindEnvironmentByNameAsync(name, projectId, Ct))?.Id);
        }
        Assert.Equal(
            (await port.GetEnvironmentChecksAsync(10, Ct)).Select(check => check.Id),
            (await facade.GetEnvironmentChecksAsync(10, Ct)).Select(check => check.Id));
    }

    /// <summary>DEPLOY-29: whatever the case of the name, and never a shared environment nor another project's.</summary>
    [Fact]
    public async Task TheProductionEnvironments_AreTheProjectsOwn_WhateverTheCaseOfTheirName()
    {
        await SeedAsync();
        _db.Environments.AddRange(
            new Data.Entities.Environment { Id = 14, Name = "Production", ProjectId = 1 },
            new Data.Entities.Environment { Id = 15, Name = "preprod", ProjectId = 1 });
        await _db.SaveChangesAsync(Ct);

        Assert.Equal([10, 14], (await new PipelineEnvironmentRepository(_db).FindProductionEnvironmentsAsync(1, Ct)).Select(found => found.Id));
        Assert.Equal([11], (await Facade().FindProductionEnvironmentsAsync(2, Ct)).Select(found => found.Id));
        Assert.Empty(await Facade().FindProductionEnvironmentsAsync(3, Ct));
    }

    /// <summary>2026-11-22: the production server the wizard recorded is read from the project's own library
    /// <c>&lt;slug&gt;.prod</c> only: never another project's library of the same name, never an environment's library, never
    /// another key; an empty entry names nothing. The facade answers the same.</summary>
    [Fact]
    public async Task TheRecordedProductionServer_IsTheDeployServerEntryOfTheProjectsOwnProdLibrary()
    {
        await SeedAsync();
        _db.Projects.Add(new Project { Id = 3, Name = "Empty Entry" });
        _db.VariableLibraries.AddRange(
            new VariableLibrary
            {
                Id = 50,
                Name = "app.prod",
                ProjectId = 1,
                Entries = [new VariableLibraryEntry { Key = "DOMAIN", Value = "app.example.test" },
                    new VariableLibraryEntry { Key = "DEPLOY_SERVER", Value = " vps-app " }]
            },
            new VariableLibrary
            {
                Id = 51,
                Name = "app.share",
                ProjectId = 1,
                Entries = [new VariableLibraryEntry { Key = "DEPLOY_SERVER", Value = "vps-share" }]
            },
            new VariableLibrary
            {
                Id = 52,
                Name = "other.prod",
                EnvironmentId = 11,
                Entries = [new VariableLibraryEntry { Key = "DEPLOY_SERVER", Value = "vps-environment" }]
            },
            new VariableLibrary
            {
                Id = 53,
                Name = "empty-entry.prod",
                ProjectId = 3,
                Entries = [new VariableLibraryEntry { Key = "DEPLOY_SERVER", Value = "   " }]
            });
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
        IPipelineEnvironmentReader port = new PipelineEnvironmentRepository(_db);

        Assert.Equal("vps-app", await port.FindRecordedProductionServerAsync(1, Ct));
        Assert.Null(await port.FindRecordedProductionServerAsync(2, Ct));
        Assert.Null(await port.FindRecordedProductionServerAsync(3, Ct));
        Assert.Null(await port.FindRecordedProductionServerAsync(404, Ct));
        Assert.Equal("vps-app", await Facade().FindRecordedProductionServerAsync(1, Ct));
    }

    public void Dispose() => _db.Dispose();
}
