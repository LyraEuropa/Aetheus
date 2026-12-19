// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// Candidate run 5303 (2026-12-16): the launch preflight admitted aetheus-security because the Linux runner reported the
/// scanner manifest the backend embeds, then the placement chose the less busy Windows runner, whose newer agent
/// (ADR-062: the agent ships on its own series) reported another manifest, and the scanner task factory refused every
/// scanner step. The placement now chooses a runner reporting the backend manifest when one is online, for the scanner
/// stages of a candidate-triggered run and for the workspace those stages follow. Runs that need no candidate manifest,
/// and stages without a scanner, keep the load-based choice. Real resolver over an in-memory database.
/// </summary>
public sealed class ScannerManifestRunnerPlacementTests : IDisposable
{
    private const int OrganizationId = 7;
    // Any digest but the backend's. It was 7eff6e9c..., the LF fingerprint of the current scanner-manifest.json, which a
    // CRLF checkout hashed differently: since the fingerprint ignores line endings it is the backend's own on every host.
    private const string NewerAgentManifest = "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff";
    private readonly AppDbContext _db;
    private readonly PipelineServerResolver _reader;
    private readonly PipelineDispatchServerResolver _resolver;

    public ScannerManifestRunnerPlacementTests()
    {
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
        _reader = new PipelineServerResolver(_db);
        _resolver = new PipelineDispatchServerResolver(_reader);
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, string> CandidateVariables() =>
        new(StringComparer.Ordinal) { ["UPSTREAM_PIPELINE"] = "aetheus-candidate" };

    private void AddServer(int id, string name, OsType os, string? manifest, ServerStatus status = ServerStatus.Online) =>
        _db.Servers.Add(new Server
        {
            Id = id,
            Name = name,
            Hostname = name,
            OrganizationId = OrganizationId,
            Status = status,
            OsType = os,
            PipelineRunnerEnabled = true,
            DockerAvailable = true,
            Tags = "[]",
            AgentProtocolVersion = AgentProtocol.CurrentVersion,
            AgentCapabilitiesJson = $"[\"{AgentCapabilities.PipelineBuild}\"]",
            ScannerCapabilitiesJson = manifest is null ? null : $"[\"scanner-manifest:sha256:{manifest}\"]"
        });

    // The first choice by load is server 1, the Windows agent of the newer series (the order the tests of the
    // control case below prove); server 2 is the Linux agent reporting the backend's manifest.
    private async Task SeedFleetAsync(ServerStatus linuxStatus = ServerStatus.Online)
    {
        AddServer(1, "desktop", OsType.Windows, NewerAgentManifest);
        AddServer(2, "vps", OsType.Linux, ScannerManifestCatalog.Sha256, linuxStatus);
        await _db.SaveChangesAsync(Ct);
    }

    private static PipelineStageDefinition ScanSource() => new()
    {
        Name = "Scan source",
        Steps = [new PipelineStepDefinition { Name = "Scan secrets", Type = "scanner", Scanner = "gitleaks" }]
    };

    private Task<Server?> ResolveAsync(PipelineStageDefinition stage, Dictionary<string, string> variables) =>
        _resolver.ResolveServerForTargetAsync(stage, variables, OrganizationId, false, null, Ct);

    [Fact]
    public async Task ScannerStageOfACandidate_GoesToTheRunnerReportingTheBackendManifest()
    {
        await SeedFleetAsync();

        var server = await ResolveAsync(ScanSource(), CandidateVariables());

        Assert.Equal(2, server?.Id);
    }

    [Fact]
    public async Task ScannerStageOfARunWithoutCandidate_KeepsTheLoadBasedChoice()
    {
        await SeedFleetAsync();

        Assert.Equal(1, (await ResolveAsync(ScanSource(), new Dictionary<string, string>()))?.Id);
    }

    [Fact]
    public async Task ShellStageOfACandidate_KeepsTheLoadBasedChoice()
    {
        await SeedFleetAsync();
        var stage = new PipelineStageDefinition
        {
            Name = "Build",
            Steps = [new PipelineStepDefinition { Name = "build", Shell = "dotnet build" }]
        };

        Assert.Equal(1, (await ResolveAsync(stage, CandidateVariables()))?.Id);
    }

    [Fact]
    public async Task NoRunnerReportingTheManifestOnline_KeepsTheFirstChoiceForTheFactoryToRefuse()
    {
        await SeedFleetAsync(linuxStatus: ServerStatus.Offline);

        var server = await ResolveAsync(ScanSource(), CandidateVariables());

        Assert.Equal(1, server?.Id);
        Assert.False(PipelineScannerTaskFactory.HasCompatibleScannerManifest(server!, CandidateVariables()));
    }

    [Fact]
    public async Task ReadyStageSelector_PlacesAFreshScannerStageOnTheRunnerReportingTheManifest()
    {
        await SeedFleetAsync();
        var selector = new PipelineReadyStageServerSelector(_reader, _resolver, NullLogger.Instance);

        var resolution = await selector.ResolveAsync(
            runId: 41, "Scan source", ScanSource(), CandidateVariables(), OrganizationId,
            stageHasDeploy: false, affinityServerId: null, projectId: null, Ct);

        Assert.Equal(2, resolution.Server?.Id);
        Assert.True(PipelineScannerTaskFactory.HasCompatibleScannerManifest(resolution.Server!, CandidateVariables()));
    }

    [Fact]
    public async Task WorkspacePlacement_MovesToTheRunnerReportingTheManifestAndNarrowsTheCandidates()
    {
        await SeedFleetAsync();
        var chosen = await _db.Servers.SingleAsync(server => server.Id == 1, Ct);

        var (server, candidates) = await PipelineScannerManifestPlacement.PlaceAsync(
            _reader, chosen, [1, 2], RunnerPlacementNeeds.Of(new PipelineStageDefinition(), deploymentStage: false), Ct);

        Assert.Equal(2, server.Id);
        Assert.Equal([2], candidates);
    }

    [Fact]
    public async Task WorkspacePlacement_WithoutARunnerReportingTheManifest_KeepsChoiceAndCandidates()
    {
        AddServer(1, "desktop", OsType.Windows, NewerAgentManifest);
        AddServer(2, "other", OsType.Linux, manifest: null);
        await _db.SaveChangesAsync(Ct);
        var chosen = await _db.Servers.SingleAsync(server => server.Id == 1, Ct);

        var (server, candidates) = await PipelineScannerManifestPlacement.PlaceAsync(
            _reader, chosen, [1, 2], RunnerPlacementNeeds.Of(new PipelineStageDefinition(), deploymentStage: false), Ct);

        Assert.Equal(1, server.Id);
        Assert.Equal([1, 2], candidates);
    }

    [Fact]
    public void FollowersRunScanners_SeesAScannerStageThatFollowsTheWorkspaceOnly()
    {
        var checkout = new PipelineStageDefinition
        {
            Name = "Checkout",
            Steps = [new PipelineStepDefinition { Name = "Check out", Checkout = true }]
        };
        var pinnedScanner = ScanSource() with { Pool = "scanners" };

        Assert.True(PipelineWorkspaceRunnerStage.FollowersRunScanners(
            new PipelineYamlDefinition { Name = "aetheus-security", Stages = [checkout, ScanSource()] }));
        Assert.False(PipelineWorkspaceRunnerStage.FollowersRunScanners(
            new PipelineYamlDefinition { Name = "own-pool", Stages = [checkout, pinnedScanner] }));
        Assert.False(PipelineWorkspaceRunnerStage.FollowersRunScanners(
            new PipelineYamlDefinition { Name = "no-scanner", Stages = [checkout] }));
    }
}
