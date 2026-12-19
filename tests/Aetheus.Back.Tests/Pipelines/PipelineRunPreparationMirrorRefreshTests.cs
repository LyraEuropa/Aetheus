// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Exceptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// A run that takes the head of a branch of the mirror of an external repository fetches the mirror first (OE-Identity
/// runs 5370: the pipeline has no <c>source:</c> block, so nothing fetched and the run built the head the last scheduled
/// fetch, up to 15 minutes old, had left). The real preparation; the Git reads and the mirror fetch are doubles.
/// </summary>
public class PipelineRunPreparationMirrorRefreshTests
{
    private const string MirrorUrl = "http://localhost:5300/git/7/omnieurope-identity.git";
    private const string StaleCommit = "22932c7cd78cfcc5ea45768c255e6661b00406bb";
    private const string FreshCommit = "ab802316e3e8497c51cd3508f74a65cc18fb65be";
    private const string StoredYaml =
        "name: Identity CI\nstages:\n  - name: Build\n    steps:\n      - name: Compile\n        shell: dotnet build";

    private readonly IPipelineGitService _pipelineGit = Substitute.For<IPipelineGitService>();
    private readonly IPipelineWorkspaceSourceResolver _workspaceSources = Substitute.For<IPipelineWorkspaceSourceResolver>();
    private readonly Pipeline _pipeline = new()
    {
        Id = 3,
        ProjectId = 7,
        Project = new Project { Id = 7, RepositoryUrl = MirrorUrl, DefaultBranch = "develop" },
        Name = "Identity CI",
        YamlDefinition = StoredYaml
    };

    private PipelineRunPreparationService Build()
    {
        var repo = Substitute.For<IPipelineRepository>();
        var parameterResolver = Substitute.For<IPipelineRunParameterResolver>();
        repo.FindPipelineAsync(_pipeline.Id, Arg.Any<CancellationToken>()).Returns(_pipeline);
        repo.GetPipelineOrganizationIdAsync(_pipeline.Id, Arg.Any<CancellationToken>()).Returns(1);
        parameterResolver.ResolveCandidateTargetServerIdsAsync(
            Arg.Any<PipelineYamlDefinition>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns([]);
        return new PipelineRunPreparationService(
            repo, _pipelineGit, new PipelineTemplateResolver(repo), parameterResolver, _workspaceSources,
            new ConfigurationBuilder().Build(), NullLogger<PipelineRunPreparationService>.Instance);
    }

    private static PipelineSourceDto Head(string commit) =>
        new() { RepositoryId = 4, CloneUrl = MirrorUrl, Branch = "develop", CommitHash = commit };

    [Fact]
    public async Task APinnedBranchHead_IsReadAgainAfterTheMirrorWasFetched()
    {
        var ct = TestContext.Current.CancellationToken;
        // The first read sees the head of the last scheduled fetch, the second one what the fetch brought.
        _pipelineGit.GetPipelineSourceAsync(7, _pipeline.Name, Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<int?>())
            .Returns(Head(StaleCommit), Head(FreshCommit));
        _workspaceSources.RefreshSourceMirrorAsync(4, Arg.Any<CancellationToken>()).Returns(true);

        var result = await Build().PrepareRunAsync(3, null, null, null, ct);

        Assert.Equal(FreshCommit, result!.CommitHash);
        await _workspaceSources.Received(1).RefreshSourceMirrorAsync(4, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ARepositoryThatIsNotAMirror_KeepsItsHead_WithoutASecondRead()
    {
        var ct = TestContext.Current.CancellationToken;
        _pipelineGit.GetPipelineSourceAsync(7, _pipeline.Name, Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<int?>())
            .Returns(Head(FreshCommit));
        _workspaceSources.RefreshSourceMirrorAsync(4, Arg.Any<CancellationToken>()).Returns(false);

        var result = await Build().PrepareRunAsync(3, null, null, null, ct);

        Assert.Equal(FreshCommit, result!.CommitHash);
        await _pipelineGit.Received(1).GetPipelineSourceAsync(
            7, _pipeline.Name, Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<int?>());
    }

    [Fact]
    public async Task ACommitOverride_NeverFetchesTheMirror()
    {
        var ct = TestContext.Current.CancellationToken;
        _pipelineGit.GetPipelineSourceAsync(7, _pipeline.Name, Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<int?>())
            .Returns(Head(StaleCommit));

        var result = await Build().PrepareRunAsync(3, null, null, FreshCommit, ct);

        Assert.Equal(FreshCommit, result!.CommitHash);
        await _workspaceSources.DidNotReceive().RefreshSourceMirrorAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ARemoteThatCannotBeFetched_RefusesTheRun_NeverBuildsAStaleHead()
    {
        var ct = TestContext.Current.CancellationToken;
        _pipelineGit.GetPipelineSourceAsync(7, _pipeline.Name, Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<int?>())
            .Returns(Head(StaleCommit));
        _workspaceSources.RefreshSourceMirrorAsync(4, Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new BadRequestException("could not resolve host github.com"));

        var refusal = await Assert.ThrowsAsync<BadRequestException>(() => Build().PrepareRunAsync(3, null, null, null, ct));

        Assert.Contains("could not resolve host github.com", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadingTheLaunchDialogParameters_NeverFetchesTheMirror()
    {
        var ct = TestContext.Current.CancellationToken;
        _pipelineGit.GetPipelineSourceAsync(7, _pipeline.Name, Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<int?>())
            .Returns(Head(StaleCommit));

        await Build().GetRunParametersAsync(3, null, ct);

        await _workspaceSources.DidNotReceive().RefreshSourceMirrorAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }
}
