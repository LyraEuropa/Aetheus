// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// PLAN-002 (ADR-065), matrix legs: a leg that needs Docker (a scanner step) and was handed the stage's runner without
/// Docker goes to an agent of the same selector that reports Docker; with no Docker agent the stage's runner stays, so
/// the isolation check refuses it as before; a shell leg keeps the stage's runner. Real resolver over an in-memory database.
/// </summary>
public sealed class DockerMatrixLegRunnerSelectionTests : IDisposable
{
    private const int OrganizationId = 7;
    private readonly AppDbContext _db;
    private readonly PipelineServerResolver _reader;
    private readonly PipelineDispatchServerResolver _resolver;

    public DockerMatrixLegRunnerSelectionTests()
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

    private async Task<Server> SeedPoolAsync(bool secondHasDocker)
    {
        AddServer(1, "win-a", docker: false);
        AddServer(2, "win-b", docker: secondHasDocker);
        _db.AgentPools.Add(new AgentPool { Id = 1, Name = "windows", OrganizationId = OrganizationId });
        _db.AgentPoolServers.Add(new AgentPoolServer { AgentPoolId = 1, ServerId = 1 });
        _db.AgentPoolServers.Add(new AgentPoolServer { AgentPoolId = 1, ServerId = 2 });
        await _db.SaveChangesAsync(Ct);
        return await _db.Servers.SingleAsync(s => s.Id == 1, Ct);
    }

    private static PipelineStageDefinition Stage(PipelineStepDefinition step) => new()
    {
        Name = "Security",
        Pool = "windows",
        Matrix = new Dictionary<string, List<string>> { ["os"] = ["windows"] },
        Steps = [step]
    };

    private static PipelineStageDefinition ScannerStage()
        => Stage(new PipelineStepDefinition { Name = "Scan secrets", Type = "scanner", Scanner = "gitleaks" });

    private Task<Server?> ResolveLegAsync(PipelineStageDefinition stage, Server stageServer) =>
        PipelineMatrixLegServerResolver.ResolveAsync(
            _reader, _resolver, runId: 41, stage, new Dictionary<string, string> { ["os"] = "windows" }, stageServer,
            stageIsContainer: false, OrganizationId, projectId: null, Ct);

    [Fact]
    public async Task MixedPool_ScannerLeg_GoesToTheAgentThatReportsDocker()
    {
        var stageServer = await SeedPoolAsync(secondHasDocker: true);

        var leg = await ResolveLegAsync(ScannerStage(), stageServer);

        Assert.Equal(2, leg?.Id);
        Assert.Null(PipelineRunHelpers.CheckIsolationPolicy("Security", ScannerStage(), leg!));
    }

    [Fact]
    public async Task PoolWithoutDocker_ScannerLeg_KeepsTheStageRunnerAndIsRefusedAsBefore()
    {
        var stageServer = await SeedPoolAsync(secondHasDocker: false);

        var leg = await ResolveLegAsync(ScannerStage(), stageServer);

        Assert.Equal(1, leg?.Id);
        var refusal = PipelineRunHelpers.CheckIsolationPolicy("Security", ScannerStage(), leg!);
        Assert.NotNull(refusal);
        Assert.Contains("runner 'win-a' has no Docker available", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MixedPool_ShellLeg_KeepsTheStageRunner()
    {
        var stageServer = await SeedPoolAsync(secondHasDocker: true);

        var leg = await ResolveLegAsync(
            Stage(new PipelineStepDefinition { Name = "build", Shell = "dotnet build" }), stageServer);

        Assert.Equal(1, leg?.Id);
    }

    [Fact]
    public async Task ImportedPipeline_ScannerLeg_StaysOnTheServersLinkedToItsProject()
    {
        var stageServer = await SeedPoolAsync(secondHasDocker: true);
        _db.Projects.Add(new Project { Id = 5, Name = "imported", OrganizationId = OrganizationId });
        _db.Pipelines.Add(new Pipeline
        {
            Id = 9,
            Name = "imported",
            ProjectId = 5,
            YamlDefinition = "c",
            ExternalImportCommit = "abc"
        });
        _db.PipelineRuns.Add(new PipelineRun { Id = 41, PipelineId = 9 });
        _db.ProjectServers.Add(new ProjectServer { ProjectId = 5, ServerId = 1 });
        await _db.SaveChangesAsync(Ct);

        var leg = await PipelineMatrixLegServerResolver.ResolveAsync(
            _reader, _resolver, runId: 41, ScannerStage(), new Dictionary<string, string> { ["os"] = "windows" },
            stageServer, stageIsContainer: false, OrganizationId, projectId: 5, Ct);

        Assert.Equal(1, leg?.Id);
    }
}
