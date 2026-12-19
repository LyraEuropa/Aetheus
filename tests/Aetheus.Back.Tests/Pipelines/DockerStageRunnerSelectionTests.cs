// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// PLAN-002 (ADR-065): a stage that needs Docker (a scanner step, or <c>isolation: container</c>) is given only to an
/// agent that reports Docker when the servers its selector allows include one. In a pool mixing Windows agents with and
/// without Docker it goes to the Docker one instead of being refused on the first; with no Docker agent at all the first
/// runner stays chosen, so the placement refuses it with the same sentence as before (or waits for a restarted agent,
/// R-61). A stage that needs no Docker keeps its runner. Real resolver over an in-memory database.
/// </summary>
public sealed class DockerStageRunnerSelectionTests : IDisposable
{
    private const int OrganizationId = 7;
    private readonly AppDbContext _db;
    private readonly PipelineServerResolver _reader;
    private readonly PipelineDispatchServerResolver _resolver;

    public DockerStageRunnerSelectionTests()
    {
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
        _reader = new PipelineServerResolver(_db);
        _resolver = new PipelineDispatchServerResolver(_reader);
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void AddServer(int id, string name, bool docker) =>
        _db.Servers.Add(new Server
        {
            Id = id,
            Name = name,
            Hostname = name,
            OrganizationId = OrganizationId,
            Status = ServerStatus.Online,
            OsType = OsType.Windows,
            PipelineRunnerEnabled = true,
            DockerAvailable = docker,
            Tags = "[]",
            AgentProtocolVersion = AgentProtocol.CurrentVersion,
            AgentCapabilitiesJson = $"[\"{AgentCapabilities.PipelineBuild}\"]"
        });

    private async Task SeedPoolAsync(bool secondHasDocker)
    {
        AddServer(1, "win-a", docker: false);
        AddServer(2, "win-b", docker: secondHasDocker);
        _db.AgentPools.Add(new AgentPool { Id = 1, Name = "windows", OrganizationId = OrganizationId });
        _db.AgentPoolServers.Add(new AgentPoolServer { AgentPoolId = 1, ServerId = 1 });
        _db.AgentPoolServers.Add(new AgentPoolServer { AgentPoolId = 1, ServerId = 2 });
        await _db.SaveChangesAsync(Ct);
    }

    private static PipelineStageDefinition ScannerStage(string? pool = "windows") => new()
    {
        Name = "Security",
        Pool = pool,
        Os = "windows",
        Steps = [new PipelineStepDefinition { Name = "Scan secrets", Type = "scanner", Scanner = "gitleaks" }]
    };

    private Task<Server?> ResolveAsync(PipelineStageDefinition stage) =>
        _resolver.ResolveServerForTargetAsync(stage, new Dictionary<string, string>(), OrganizationId, false, null, Ct);

    [Fact]
    public async Task MixedPool_ScannerStage_GoesToTheAgentThatReportsDocker()
    {
        await SeedPoolAsync(secondHasDocker: true);

        var server = await ResolveAsync(ScannerStage());

        Assert.Equal(2, server?.Id);
        Assert.Null(PipelineRunHelpers.CheckIsolationPolicy("Security", ScannerStage(), server!));
    }

    [Fact]
    public async Task MixedPool_ContainerStage_GoesToTheAgentThatReportsDocker()
    {
        await SeedPoolAsync(secondHasDocker: true);
        var stage = new PipelineStageDefinition
        {
            Name = "Build",
            Pool = "windows",
            Isolation = new PipelineIsolationDefinition { Mode = PipelineIsolationDefinition.ModeContainer, Image = "mcr.microsoft.com/dotnet/sdk:11.0" },
            Steps = [new PipelineStepDefinition { Name = "build", Shell = "dotnet build" }]
        };

        Assert.Equal(2, (await ResolveAsync(stage))?.Id);
    }

    [Fact]
    public async Task MixedPoolWithoutSelector_ScannerStage_GoesToTheAgentThatReportsDocker()
    {
        await SeedPoolAsync(secondHasDocker: true);

        Assert.Equal(2, (await ResolveAsync(ScannerStage(pool: null)))?.Id);
    }

    [Fact]
    public async Task PoolWithoutDocker_ScannerStage_KeepsTheFirstRunnerAndIsRefusedAsBefore()
    {
        await SeedPoolAsync(secondHasDocker: false);

        var server = await ResolveAsync(ScannerStage());

        Assert.Equal(1, server?.Id);
        var refusal = PipelineRunHelpers.CheckIsolationPolicy("Security", ScannerStage(), server!);
        Assert.NotNull(refusal);
        Assert.Contains("runner 'win-a' has no Docker available", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MixedPool_ShellStage_KeepsItsRunner()
    {
        await SeedPoolAsync(secondHasDocker: true);
        var stage = new PipelineStageDefinition
        {
            Name = "Build",
            Pool = "windows",
            Steps = [new PipelineStepDefinition { Name = "build", Shell = "dotnet build" }]
        };

        Assert.Equal(1, (await ResolveAsync(stage))?.Id);
    }

    [Fact]
    public async Task AffinityRunnerWithoutDocker_ScannerStage_GoesToTheAgentThatReportsDocker()
    {
        await SeedPoolAsync(secondHasDocker: true);
        var selector = new PipelineReadyStageServerSelector(_reader, _resolver, NullLogger.Instance);

        var resolution = await selector.ResolveAsync(
            runId: 41, "Security", ScannerStage(), new Dictionary<string, string>(), OrganizationId,
            stageHasDeploy: false, affinityServerId: 1, projectId: null, Ct);

        Assert.Equal(2, resolution.Server?.Id);
    }

    [Fact]
    public async Task AffinityRunnerWithoutDocker_ShellStage_KeepsTheAffinityRunner()
    {
        await SeedPoolAsync(secondHasDocker: true);
        var selector = new PipelineReadyStageServerSelector(_reader, _resolver, NullLogger.Instance);
        var stage = new PipelineStageDefinition
        {
            Name = "Build",
            Pool = "windows",
            Steps = [new PipelineStepDefinition { Name = "build", Shell = "dotnet build" }]
        };

        var resolution = await selector.ResolveAsync(
            runId: 41, "Build", stage, new Dictionary<string, string>(), OrganizationId,
            stageHasDeploy: false, affinityServerId: 1, projectId: null, Ct);

        Assert.Equal(1, resolution.Server?.Id);
    }
}
