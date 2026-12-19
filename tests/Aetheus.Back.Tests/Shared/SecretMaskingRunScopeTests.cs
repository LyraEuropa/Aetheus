// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;

namespace Aetheus.Back.Tests;

/// <summary>
/// The secrets masked out of a run's logs must be the ones that run received: the vaults of the
/// definition it executes (its own snapshot, template vaults merged in, possibly another branch than the
/// stored copy) resolved against the project the run resolves them against (the pipeline's own, or the one
/// of the environment or project server that owns the pipeline). Real repository over the in-memory
/// provider, so the queries are exercised and not a double.
/// </summary>
public sealed class SecretMaskingRunScopeTests : IDisposable
{
    private const string Secret = "Tr0ub4dor-prod-password";
    private readonly AppDbContext _db;
    private readonly SecretMaskingService _sut;

    public SecretMaskingRunScopeTests()
    {
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        var encryption = Substitute.For<IEncryptionService>();
        encryption.DecryptValue(Arg.Any<string>()).Returns(call => call.Arg<string>()["enc:".Length..]);
        _sut = new SecretMaskingService(
            new SecretMaskingRepository(_db), encryption, new MemoryCache(new MemoryCacheOptions()));
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task MaskAsync_VaultDeclaredOnlyByTheRunSnapshot_IsMasked()
    {
        var ct = TestContext.Current.CancellationToken;
        var project = new Project { Name = "P", Description = "d" };
        _db.Projects.Add(project);
        await _db.SaveChangesAsync(ct);
        await AddVaultAsync("prod-secrets", projectId: project.Id, ct);
        // The stored copy extends a template and names no vault; the snapshot the run executes is the
        // resolved definition, where the template's vault was merged in.
        var pipeline = new Pipeline { Name = "deploy", ProjectId = project.Id, YamlDefinition = "extends: delivery\nstages: []" };
        _db.Pipelines.Add(pipeline);
        await _db.SaveChangesAsync(ct);
        var run = new PipelineRun { PipelineId = pipeline.Id, YamlSnapshot = "vaults:\n- prod-secrets\nstages: []" };
        _db.PipelineRuns.Add(run);
        await _db.SaveChangesAsync(ct);

        var masked = await _sut.MaskAsync($"connecting with {Secret}", run.Id, ct);

        Assert.Equal("connecting with ***", masked);
    }

    [Fact]
    public async Task MaskAsync_RunWithoutSnapshot_FallsBackToTheStoredDefinition()
    {
        var ct = TestContext.Current.CancellationToken;
        var project = new Project { Name = "P", Description = "d" };
        _db.Projects.Add(project);
        await _db.SaveChangesAsync(ct);
        await AddVaultAsync("prod-secrets", projectId: project.Id, ct);
        var pipeline = new Pipeline { Name = "deploy", ProjectId = project.Id, YamlDefinition = "vaults:\n- prod-secrets\nstages: []" };
        _db.Pipelines.Add(pipeline);
        await _db.SaveChangesAsync(ct);
        var run = new PipelineRun { PipelineId = pipeline.Id, YamlSnapshot = null };
        _db.PipelineRuns.Add(run);
        await _db.SaveChangesAsync(ct);

        var masked = await _sut.MaskAsync($"connecting with {Secret}", run.Id, ct);

        Assert.Equal("connecting with ***", masked);
    }

    [Fact]
    public async Task MaskAsync_PipelineOwnedByAnEnvironment_MasksItsProjectVault()
    {
        var ct = TestContext.Current.CancellationToken;
        var project = new Project { Name = "P", Description = "d" };
        _db.Projects.Add(project);
        await _db.SaveChangesAsync(ct);
        var environment = new Data.Entities.Environment { Name = "prod", ProjectId = project.Id };
        _db.Environments.Add(environment);
        await _db.SaveChangesAsync(ct);
        await AddVaultAsync("prod-secrets", projectId: project.Id, ct);
        // Owned by the environment: the pipeline's own ProjectId is null, the run resolves its vaults
        // against the environment's project.
        var pipeline = new Pipeline { Name = "deploy", EnvironmentId = environment.Id, YamlDefinition = "vaults:\n- prod-secrets\nstages: []" };
        _db.Pipelines.Add(pipeline);
        await _db.SaveChangesAsync(ct);
        var run = new PipelineRun { PipelineId = pipeline.Id, YamlSnapshot = pipeline.YamlDefinition };
        _db.PipelineRuns.Add(run);
        await _db.SaveChangesAsync(ct);

        var masked = await _sut.MaskAsync($"connecting with {Secret}", run.Id, ct);

        Assert.Equal("connecting with ***", masked);
    }

    [Fact]
    public async Task MaskAsync_PipelineOwnedByAProjectServer_MasksItsProjectVault()
    {
        var ct = TestContext.Current.CancellationToken;
        var project = new Project { Name = "P", Description = "d" };
        var server = new Server { Name = "s", Hostname = "s.example.org" };
        _db.AddRange(project, server);
        await _db.SaveChangesAsync(ct);
        var projectServer = new ProjectServer { ProjectId = project.Id, ServerId = server.Id };
        _db.ProjectServers.Add(projectServer);
        await _db.SaveChangesAsync(ct);
        await AddVaultAsync("prod-secrets", projectId: project.Id, ct);
        var pipeline = new Pipeline { Name = "deploy", ProjectServerId = projectServer.Id, YamlDefinition = "vaults:\n- prod-secrets\nstages: []" };
        _db.Pipelines.Add(pipeline);
        await _db.SaveChangesAsync(ct);
        var run = new PipelineRun { PipelineId = pipeline.Id, YamlSnapshot = pipeline.YamlDefinition };
        _db.PipelineRuns.Add(run);
        await _db.SaveChangesAsync(ct);

        var masked = await _sut.MaskAsync($"connecting with {Secret}", run.Id, ct);

        Assert.Equal("connecting with ***", masked);
    }

    private async Task AddVaultAsync(string name, int? projectId, CancellationToken ct)
    {
        var vault = new Vault { Name = name, Description = "d", ProjectId = projectId };
        _db.Vaults.Add(vault);
        await _db.SaveChangesAsync(ct);
        _db.VaultSecrets.Add(new VaultSecret { VaultId = vault.Id, Key = "DB_PASSWORD", EncryptedValue = "enc:" + Secret });
        await _db.SaveChangesAsync(ct);
    }
}
