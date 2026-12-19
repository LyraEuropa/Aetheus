// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.AgentUpdate;
using Aetheus.Back.Components.AppBackups;
using Aetheus.Back.Components.Artifacts;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary><c>artifact_source_selector: adoptable-agent-release</c> restores the agent release a
/// backend of the step's <c>agent_series</c> would adopt (ADR-062), chosen by the agent release catalog
/// among the releases of the step's artifact, pipeline and project; with none, the restore fails
/// instead of falling back to another lookup.</summary>
public sealed class PipelineAdoptableAgentReleaseSourceTests
{
    private const int RunId = 10;
    private const int ProjectId = 7;
    private const string Commit = "a1b2c3d4e5f6a7b8c9d0e1f2a3b4c5d6e7f8a9b0";
    private const string ArtifactName = "AgentRelease-artifacts";
    private const string SourcePipeline = "aetheus-agent";
    private static readonly string Sha = new('c', 64);
    private static readonly AgentReleaseSeries Series = new(1, 7);

    private readonly IPipelineRepository _repo = Substitute.For<IPipelineRepository>();
    private readonly IArtifactRepository _artifacts = Substitute.For<IArtifactRepository>();
    private readonly IPublishedAgentReleaseStore _releases = Substitute.For<IPublishedAgentReleaseStore>();
    private readonly IAdoptableAgentReleaseFinder _finder = Substitute.For<IAdoptableAgentReleaseFinder>();

    public PipelineAdoptableAgentReleaseSourceTests()
    {
        var currentPipeline = new Pipeline { Id = 1, Name = "aetheus-qa-extended", ProjectId = ProjectId };
        _repo.GetPipelineRunWithPipelineAsync(RunId, Arg.Any<CancellationToken>())
            .Returns(new PipelineRun { Id = RunId, Pipeline = currentPipeline, CommitHash = Commit });
        _repo.GetPipelineProjectIdAsync(currentPipeline, Arg.Any<CancellationToken>()).Returns(ProjectId);
        // The finder is the agent release catalog, tested on its own (AgentReleaseCatalogTests): here it
        // adopts the first release the step-scoped store lists, enough to see what the factory hands it.
        _finder.FindAdoptableAsync(Arg.Any<IPublishedAgentReleaseStore>(), Series, Arg.Any<CancellationToken>())
            .Returns(async call =>
                (await call.Arg<IPublishedAgentReleaseStore>().ListAsync(call.Arg<CancellationToken>())).FirstOrDefault());
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private PipelineArtifactTaskFactory Factory(IPublishedAgentReleaseStore? releases) => new(
        _repo, _artifacts, Substitute.For<IEncryptionService>(), new FakeTimeProvider(),
        Substitute.For<IBackupRepository>(), releases, releases is null ? null : _finder);

    private static PipelineStepDefinition Step(
        string artifact = ArtifactName, string pipeline = SourcePipeline, string? series = "1.7") => new()
        {
            Name = "restore",
            Artifact = artifact,
            ArtifactSourcePipeline = pipeline,
            ArtifactSourceSelector = PipelineArtifactTaskFactory.AdoptableAgentReleaseSelector,
            AgentSeries = series
        };

    private static PublishedAgentReleaseArtifact Published(int id, string sha = "", long size = 10) =>
        new(id, Commit, DateTime.UnixEpoch, "develop", 5, "aetheus", sha.Length == 0 ? Sha : sha, size);

    private PipelineArtifact Stored(int id, int? projectId = ProjectId, string name = ArtifactName, string pipeline = SourcePipeline)
    {
        var artifact = new PipelineArtifact
        {
            Id = id,
            ProjectId = projectId,
            Name = name,
            Sha256 = Sha,
            SizeBytes = 10,
            Pipeline = new Pipeline { Name = pipeline }
        };
        _artifacts.FindAsync(id, Arg.Any<CancellationToken>()).Returns(artifact);
        return artifact;
    }

    private Task<(PipelineArtifact? Artifact, PipelineProblem? Error)> ResolveAsync(
        IPublishedAgentReleaseStore? releases,
        PipelineStepDefinition? step = null,
        Dictionary<string, string>? variables = null) =>
        Factory(releases).ResolveArtifactSourceAsync(
            RunId, variables ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), step ?? Step(), Ct);

    [Fact]
    public async Task TheReleaseTheCatalogWouldAdopt_IsRestored()
    {
        Stored(2);
        var chosen = Stored(1);
        _releases.ListAsync(Ct).Returns([Published(2), Published(1)]);
        _finder.FindAdoptableAsync(Arg.Any<IPublishedAgentReleaseStore>(), Series, Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                // As the catalog does: it reads the scoped list, then picks (here, not the first).
                await call.Arg<IPublishedAgentReleaseStore>().ListAsync(call.Arg<CancellationToken>());
                return (PublishedAgentReleaseArtifact?)Published(1);
            });

        var (artifact, error) = await ResolveAsync(_releases);

        Assert.Same(chosen, artifact);
        Assert.Null(error);
    }

    [Fact]
    public async Task TheSeries_IsTheStepsAgentSeries_AfterSubstitution()
    {
        var stored = Stored(1);
        _releases.ListAsync(Ct).Returns([Published(1)]);
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["AETHEUS_AGENT_SERIES"] = "1.7.0" };

        var (artifact, error) = await ResolveAsync(_releases, Step(series: "$(AETHEUS_AGENT_SERIES)"), variables);

        Assert.Same(stored, artifact);
        Assert.Null(error);
        await _finder.Received(1).FindAdoptableAsync(Arg.Any<IPublishedAgentReleaseStore>(), Series, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("$(AETHEUS_AGENT_SERIES)")]
    [InlineData("1")]
    [InlineData("1.x")]
    public async Task AMissingOrInvalidSeries_FailsWithoutAskingTheCatalog(string? series)
    {
        Stored(1);
        _releases.ListAsync(Ct).Returns([Published(1)]);

        var (artifact, error) = await ResolveAsync(_releases, Step(series: series));

        Assert.Null(artifact);
        Assert.Equal(PipelineProblemCodes.ArtifactAgentSeriesInvalid, error!.Code);
        await _finder.DidNotReceiveWithAnyArgs().FindAdoptableAsync(default!, default, Ct);
    }

    [Fact]
    public async Task NoAdoptableRelease_FailsWithTheReason_AndNeverFallsBack()
    {
        _releases.ListAsync(Ct).Returns(Array.Empty<PublishedAgentReleaseArtifact>());

        var (artifact, error) = await ResolveAsync(_releases);

        Assert.Null(artifact);
        Assert.Equal(PipelineProblemCodes.ArtifactNoAdoptableAgentRelease, error!.Code);
        Assert.Equal("1.7", error.Parameters["series"]);
        Assert.False(PipelineArtifactProblems.IsProducerArtifactUnavailable(error));
        await _artifacts.DidNotReceiveWithAnyArgs().FindLatestSuccessfulPipelineArtifactAsync(default, default!, default!, Ct);
        await _artifacts.DidNotReceiveWithAnyArgs().FindSuccessfulPipelineArtifactByCommitAsync(default, default!, default!, default!, Ct);
    }

    [Fact]
    public async Task WithoutTheAgentReleaseStore_NothingIsAdoptable()
    {
        var (artifact, error) = await ResolveAsync(releases: null);

        Assert.Null(artifact);
        Assert.Equal(PipelineProblemCodes.ArtifactNoAdoptableAgentRelease, error!.Code);
    }

    [Fact]
    public async Task AReleaseOfAnotherProject_IsNotShownToTheCatalog()
    {
        Stored(2, projectId: 99);
        var own = Stored(1);
        _releases.ListAsync(Ct).Returns([Published(2), Published(1)]);

        var (artifact, _) = await ResolveAsync(_releases);

        Assert.Same(own, artifact);
    }

    [Fact]
    public async Task AStepNamingAnotherArtifactOrPipeline_RestoresNothing()
    {
        Stored(1);
        _releases.ListAsync(Ct).Returns([Published(1)]);

        var (otherArtifact, artifactError) = await ResolveAsync(_releases, Step(artifact: "ApplicationPayload-artifacts"));
        var (otherPipeline, pipelineError) = await ResolveAsync(_releases, Step(pipeline: "aetheus-ci"));

        Assert.Null(otherArtifact);
        Assert.Equal(PipelineProblemCodes.ArtifactNoAdoptableAgentRelease, artifactError!.Code);
        Assert.Null(otherPipeline);
        Assert.Equal(PipelineProblemCodes.ArtifactNoAdoptableAgentRelease, pipelineError!.Code);
    }

    [Fact]
    public async Task ARowWhoseDigestNoLongerMatchesTheListedRelease_IsNotShownToTheCatalog()
    {
        Stored(1);
        _releases.ListAsync(Ct).Returns([Published(1, sha: new string('d', 64)), Published(1, size: 11)]);

        var (artifact, error) = await ResolveAsync(_releases);

        Assert.Null(artifact);
        Assert.Equal(PipelineProblemCodes.ArtifactNoAdoptableAgentRelease, error!.Code);
    }

    [Fact]
    public void TheRestoreDoesNotDemandThisRunsCommit()
    {
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["BUILD_SOURCEVERSION"] = Commit };

        Assert.Null(PipelineArtifactTaskFactory.ExpectedSourceCommitFor(
            variables, releaseSelector: null, PipelineArtifactTaskFactory.AdoptableAgentReleaseSelector));
        Assert.Equal(Commit, PipelineArtifactTaskFactory.ExpectedSourceCommitFor(variables, releaseSelector: null));
    }
}
