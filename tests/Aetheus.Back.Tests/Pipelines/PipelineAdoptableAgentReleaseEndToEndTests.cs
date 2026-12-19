// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.AgentUpdate;
using Aetheus.Back.Components.AppBackups;
using Aetheus.Back.Components.Artifacts;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using static Aetheus.Back.Tests.AgentReleaseTestKit;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>The <c>adoptable-agent-release</c> restore selector, end to end with the REAL agent release
/// catalog as its finder (ADR-062): real manifests, archives and checks read from zips shaped like the
/// pipeline's artifact, through the step's own source rules. Only the stores around them are doubles. What
/// the selector restores must be what the catalog adopts.</summary>
public sealed class PipelineAdoptableAgentReleaseEndToEndTests : IDisposable
{
    private const int RunId = 10;
    private const int ProjectId = 7;
    private const string ArtifactName = "AgentRelease-artifacts";
    private const string SourcePipeline = "aetheus-agent";
    private const string FastPipeline = "aetheus-agent-release-fast";

    private static readonly string S = $"{AgentReleaseCatalog.AgentSeries().Major}.{AgentReleaseCatalog.AgentSeries().Minor}";
    private static readonly string NextMinor = $"{AgentReleaseCatalog.AgentSeries().Major}.{AgentReleaseCatalog.AgentSeries().Minor + 1}";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _cache = Path.Combine(Path.GetTempPath(), $"aetheus-adoptable-e2e-{Guid.NewGuid():N}");
    private readonly IPipelineRepository _repo = Substitute.For<IPipelineRepository>();
    private readonly IArtifactRepository _artifacts = Substitute.For<IArtifactRepository>();
    private readonly FakeAgentReleaseStore _store = new();
    private readonly AgentReleaseCatalog _catalog;

    public PipelineAdoptableAgentReleaseEndToEndTests()
    {
        var pipeline = new Pipeline { Id = 1, Name = "aetheus-qa-extended", ProjectId = ProjectId };
        _repo.GetPipelineRunWithPipelineAsync(RunId, Arg.Any<CancellationToken>())
            .Returns(new PipelineRun { Id = RunId, Pipeline = pipeline, CommitHash = Commit });
        _repo.GetPipelineProjectIdAsync(pipeline, Arg.Any<CancellationToken>()).Returns(ProjectId);
        _catalog = CreateCatalog(_cache, RunningLock(), new FakeTimeProvider(), new CapturingLogger());
    }

    public void Dispose()
    {
        _catalog.Dispose();
        if (Directory.Exists(_cache))
            Directory.Delete(_cache, recursive: true);
    }

    // The artifact row the store listed, as the artifact table holds it: same digest and size.
    private async Task StoreRowsAsync(Func<int, int?> projectOf, Func<int, string>? pipelineOf = null)
    {
        foreach (var listed in await _store.ListAsync(Ct))
        {
            var row = new PipelineArtifact
            {
                Id = listed.ArtifactId,
                ProjectId = projectOf(listed.ArtifactId),
                Name = ArtifactName,
                Sha256 = listed.Sha256,
                SizeBytes = listed.SizeBytes,
                Pipeline = new Pipeline { Name = pipelineOf?.Invoke(listed.ArtifactId) ?? SourcePipeline }
            };
            _artifacts.FindAsync(listed.ArtifactId, Arg.Any<CancellationToken>()).Returns(row);
        }
    }

    // The catalog adopts from the agent pipeline and the fast agent release pipeline (the backend's
    // AgentReleases:FastReleasePipeline), named here so the test does not depend on the shipped default.
    private static IConfiguration Configuration() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["AgentReleases:FastReleasePipeline"] = FastPipeline })
        .Build();

    private Task<(PipelineArtifact? Artifact, PipelineProblem? Error)> ResolveAsync(string stepPipeline = SourcePipeline) =>
        new PipelineArtifactTaskFactory(
            _repo, _artifacts, Substitute.For<IEncryptionService>(), new FakeTimeProvider(),
            Substitute.For<IBackupRepository>(), _store, _catalog, Configuration())
        .ResolveArtifactSourceAsync(
            RunId,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            new PipelineStepDefinition
            {
                Name = "restore",
                Artifact = ArtifactName,
                ArtifactSourcePipeline = stepPipeline,
                ArtifactSourceSelector = PipelineArtifactTaskFactory.AdoptableAgentReleaseSelector,
                AgentSeries = S
            },
            Ct);

    [Fact]
    public async Task TheSelector_RestoresWhatTheCatalogAdopts_WhateverNewerArtifactsOfAnotherSeriesOrBrokenOnesSay()
    {
        var broken = LinuxArchive($"{S}.8");
        _store.Add(1, Commit, Release($"{S}.3", LinuxArchive($"{S}.3")));
        _store.Add(2, Commit, Release($"{NextMinor}.5", LinuxArchive($"{NextMinor}.5")));
        _store.Add(3, new string('b', 40), Release($"{S}.9", LinuxArchive($"{S}.9")));
        _store.Add(4, Commit, Release($"{S}.8", broken with { Dto = broken.Dto with { Sha256 = new string('0', 64) } }), [broken]);
        await StoreRowsAsync(_ => ProjectId);

        var (artifact, error) = await ResolveAsync();
        await _catalog.RefreshAsync(_store, Ct);

        Assert.Null(error);
        Assert.Equal(1, artifact?.Id);
        Assert.Equal($"{S}.3", _catalog.Current.SoftwareVersion);
    }

    [Fact]
    public async Task WithoutAReleaseOfTheSeries_TheSelectorFailsClosed_AndNeverFallsBack()
    {
        _store.Add(1, Commit, Release($"{NextMinor}.1", LinuxArchive($"{NextMinor}.1")));
        await StoreRowsAsync(_ => ProjectId);

        var (artifact, error) = await ResolveAsync();

        Assert.Null(artifact);
        Assert.Equal(PipelineProblemCodes.ArtifactNoAdoptableAgentRelease, error!.Code);
        await _artifacts.DidNotReceiveWithAnyArgs().FindLatestSuccessfulPipelineArtifactAsync(default, default!, default!, Ct);
        await _artifacts.DidNotReceiveWithAnyArgs().FindSuccessfulPipelineArtifactByCommitAsync(default, default!, default!, default!, Ct);
    }

    [Fact]
    public async Task OnceTheCatalogServesARelease_TheSelectorNeverRestoresAnOlderOne()
    {
        _store.Add(1, Commit, Release($"{S}.3", LinuxArchive($"{S}.3")));
        _store.Add(2, Commit, Release($"{S}.5", LinuxArchive($"{S}.5")));
        await StoreRowsAsync(_ => ProjectId);
        await _catalog.RefreshAsync(_store, Ct);
        Assert.Equal(2, (await ResolveAsync()).Artifact?.Id);

        _store.Remove(2);
        var (artifact, error) = await ResolveAsync();

        Assert.Equal($"{S}.5", _catalog.Current.SoftwareVersion);
        Assert.Null(artifact);
        Assert.Equal(PipelineProblemCodes.ArtifactNoAdoptableAgentRelease, error!.Code);
    }

    [Fact]
    public async Task AReleaseTheFastPipelinePublished_IsRestored_WhenItIsTheOneTheCatalogAdopts()
    {
        _store.Add(1, Commit, Release($"{S}.3", LinuxArchive($"{S}.3")));
        _store.Add(2, Commit, Release($"{S}.5", LinuxArchive($"{S}.5")));
        await StoreRowsAsync(_ => ProjectId, id => id == 2 ? FastPipeline : SourcePipeline);

        var (artifact, error) = await ResolveAsync();
        await _catalog.RefreshAsync(_store, Ct);

        Assert.Null(error);
        Assert.Equal(2, artifact?.Id);
        Assert.Equal($"{S}.5", _catalog.Current.SoftwareVersion);
    }

    [Fact]
    public async Task ASeriesWhoseOnlyReleasesCameFromTheFastPipeline_IsNotRefused()
    {
        _store.Add(1, Commit, Release($"{S}.4", LinuxArchive($"{S}.4")));
        await StoreRowsAsync(_ => ProjectId, _ => FastPipeline);

        var (artifact, error) = await ResolveAsync();

        Assert.Null(error);
        Assert.Equal(1, artifact?.Id);
    }

    [Fact]
    public async Task AStepNamingTheFastPipeline_SeesTheAgentPipelineReleasesToo()
    {
        _store.Add(1, Commit, Release($"{S}.3", LinuxArchive($"{S}.3")));
        _store.Add(2, Commit, Release($"{S}.5", LinuxArchive($"{S}.5")));
        await StoreRowsAsync(_ => ProjectId, id => id == 2 ? FastPipeline : SourcePipeline);

        var (artifact, error) = await ResolveAsync(FastPipeline);

        Assert.Null(error);
        Assert.Equal(2, artifact?.Id);
    }

    [Fact]
    public async Task AReleaseOfAPipelineTheCatalogDoesNotAdoptFrom_IsNeverRestored()
    {
        _store.Add(1, Commit, Release($"{S}.3", LinuxArchive($"{S}.3")));
        _store.Add(2, Commit, Release($"{S}.5", LinuxArchive($"{S}.5")));
        await StoreRowsAsync(_ => ProjectId, id => id == 2 ? "aetheus-ci" : SourcePipeline);

        var (artifact, error) = await ResolveAsync();

        Assert.Null(error);
        Assert.Equal(1, artifact?.Id);
    }

    [Fact]
    public async Task AStepNamingAnUnrelatedPipeline_KeepsThatPipelineAlone_AndRestoresNothingFromTheAgentOnes()
    {
        _store.Add(1, Commit, Release($"{S}.3", LinuxArchive($"{S}.3")));
        _store.Add(2, Commit, Release($"{S}.5", LinuxArchive($"{S}.5")));
        await StoreRowsAsync(_ => ProjectId, id => id == 2 ? FastPipeline : SourcePipeline);

        var (artifact, error) = await ResolveAsync("aetheus-ci");

        Assert.Null(artifact);
        Assert.Equal(PipelineProblemCodes.ArtifactNoAdoptableAgentRelease, error!.Code);
        Assert.Equal("aetheus-ci", error.Parameters["pipeline"]);
    }

    [Fact]
    public async Task AReleaseOfAnotherProject_IsNeverRestored_TheCatalogChoosesAmongTheStepsOwn()
    {
        _store.Add(1, Commit, Release($"{S}.3", LinuxArchive($"{S}.3")));
        _store.Add(2, Commit, Release($"{S}.5", LinuxArchive($"{S}.5")));
        await StoreRowsAsync(id => id == 2 ? 99 : ProjectId);

        var (artifact, error) = await ResolveAsync();

        Assert.Null(error);
        Assert.Equal(1, artifact?.Id);
    }
}
