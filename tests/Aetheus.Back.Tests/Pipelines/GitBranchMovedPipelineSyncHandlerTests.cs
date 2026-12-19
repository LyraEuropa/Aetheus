// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Git;
using Aetheus.Back.Components.Git.Events;
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Exceptions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// What a branch the server moved itself means for pipelines: the stored definitions follow the
/// branch exactly as they do for a push, and nothing is triggered. The push counterpart is
/// <see cref="GitPushPipelineTriggerHandlerTests"/>.
/// </summary>
public sealed class GitBranchMovedPipelineSyncHandlerTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private const string DiskPath = "/srv/git/repo.git";
    private const string Yaml = "name: aetheus-demo\ntrigger: schedule\nsource_branch: main\nstages: []";

    private readonly IPipelineService _pipelineService = Substitute.For<IPipelineService>();
    private readonly IGitLightCliService _cli = Substitute.For<IGitLightCliService>();
    private readonly IUserNotificationService _userNotifications = Substitute.For<IUserNotificationService>();
    private readonly IGitLightService _repositories = Substitute.For<IGitLightService>();
    private readonly GitBranchMovedPipelineSyncHandler _sut;

    public GitBranchMovedPipelineSyncHandlerTests()
    {
        _repositories.GetAccessibleRepositoriesAsync(Arg.Any<List<int>?>(), Arg.Any<CancellationToken>())
            .Returns([new GitLightRepoDto { Id = 3, ProjectId = 7, Slug = "repo", Name = "Repo" }]);
        _sut = new GitBranchMovedPipelineSyncHandler(new PipelineDefinitionSynchronizer(
            _pipelineService, _cli, _repositories,
            new PipelineRunNotificationPublisher(Substitute.For<IPipelineRepository>(), _userNotifications),
            NullLogger<PipelineDefinitionSynchronizer>.Instance));
    }

    private static GitBranchMovedEvent Moved(string branch, string? defaultBranch = "main") =>
        new(7, 3, "repo", "Repo", defaultBranch, DiskPath,
            [new GitRefUpdate($"refs/heads/{branch}", Commit, "fedcba9876543210fedcba9876543210fedcba98")]);

    private void GivenDefinition(string fileName, string content)
    {
        _cli.GetTreeAsync(DiskPath, Commit, ".pipeline", Arg.Any<CancellationToken>())
            .Returns([new GitLightTreeEntryDto { Name = fileName, Type = GitTreeEntryType.Blob }]);
        _cli.GetBlobAsync(DiskPath, Commit, $".pipeline/{fileName}", Arg.Any<CancellationToken>())
            .Returns(new GitLightBlobDto { Path = $".pipeline/{fileName}", Content = content });
    }

    [Fact]
    public async Task Handle_SynchronizesTheDefinitionsOfTheMovedBranchTip_AndTriggersNothing()
    {
        GivenDefinition("aetheus-demo.yaml", Yaml);

        await _sut.HandleAsync(Moved("main"), TestContext.Current.CancellationToken);

        await _pipelineService.Received(1).UpsertPipelineFromYamlAsync(
            "aetheus-demo", Yaml, 7, "schedule", Arg.Any<CancellationToken>(), "main", "main", 3);
        // Looking pipelines up to trigger them is what a push does and a moved branch must not.
        await _pipelineService.DidNotReceiveWithAnyArgs().GetWebhookTriggeredPipelinesForProjectAsync(default, TestContext.Current.CancellationToken);
        await _pipelineService.DidNotReceiveWithAnyArgs().HasActiveRunAsync(default, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Handle_PassesTheMovedBranchAndTheRepositoryDefaultBranchSeparately()
    {
        GivenDefinition("aetheus-demo.yaml", Yaml);

        await _sut.HandleAsync(Moved("release", defaultBranch: "develop"), TestContext.Current.CancellationToken);

        await _pipelineService.Received(1).UpsertPipelineFromYamlAsync(
            "aetheus-demo", Yaml, 7, "schedule", Arg.Any<CancellationToken>(), "release", "develop", 3);
    }

    /// <summary>Decision 2026-11-10: a branch that moves on the mirror of an external repository never creates or
    /// updates a stored definition, even when its tip holds a valid <c>.pipeline/</c> file.</summary>
    [Fact]
    public async Task Handle_ABranchOfAnExternalMirror_NeverReadsNorUpsertsItsDefinitions()
    {
        GivenDefinition("aetheus-demo.yaml", Yaml);
        _repositories.GetAccessibleRepositoriesAsync(Arg.Any<List<int>?>(), Arg.Any<CancellationToken>())
            .Returns([new GitLightRepoDto { Id = 3, ProjectId = 7, Slug = "repo", Name = "Repo", IsExternalMirror = true }]);

        await _sut.HandleAsync(Moved("main"), TestContext.Current.CancellationToken);

        await _cli.DidNotReceive().GetTreeAsync(DiskPath, Commit, ".pipeline", Arg.Any<CancellationToken>());
        await _pipelineService.DidNotReceiveWithAnyArgs().UpsertPipelineFromYamlAsync(
            default!, default!, default, default!, TestContext.Current.CancellationToken, default, default, default);
        await _userNotifications.DidNotReceiveWithAnyArgs().RecordProjectEventAsync(default!, default!, TestContext.Current.CancellationToken);
    }

    /// <summary>Recette R-20: a copied repository (AtlasTest, a copy of Atlas) brings the other project's definitions; a
    /// name that belongs to another project creates nothing here, and the subscribers are told how to create it, without
    /// the other project being named.</summary>
    [Fact]
    public async Task Handle_AFileWhoseNameBelongsToAnotherProject_CreatesNothingAndNotifies()
    {
        GivenDefinition("aetheus-demo.yaml", Yaml);
        _pipelineService.IsPipelineNameOwnedByAnotherProjectAsync("aetheus-demo", 7, Arg.Any<CancellationToken>())
            .Returns(true);

        await _sut.HandleAsync(Moved("main"), TestContext.Current.CancellationToken);

        await _pipelineService.DidNotReceiveWithAnyArgs().UpsertPipelineFromYamlAsync(
            default!, default!, default, default!, TestContext.Current.CancellationToken, default, default, default);
        await _userNotifications.Received(1).RecordProjectEventAsync(
            "pipeline.launch-refused",
            Arg.Is<string>(payload => payload.Contains("\"PipelineName\":\"aetheus-demo.yaml\"")
                && payload.Contains("\"ProjectId\":7")
                && payload.Contains("aetheus-demo")
                && payload.Contains(".pipeline/aetheus-demo.yaml was not created")
                && payload.Contains("belongs to another project")
                && payload.Contains("Rename the pipeline")),
            Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<string?>());
    }

    /// <summary>Recette R-20: the check never stops the update of a pipeline the pushed project already has.</summary>
    [Fact]
    public async Task Handle_AFileOfAPipelineOfTheSameProject_IsStillUpdated()
    {
        GivenDefinition("aetheus-demo.yaml", Yaml);
        _pipelineService.IsPipelineNameOwnedByAnotherProjectAsync("aetheus-demo", 7, Arg.Any<CancellationToken>())
            .Returns(false);

        await _sut.HandleAsync(Moved("main"), TestContext.Current.CancellationToken);

        await _pipelineService.Received(1).UpsertPipelineFromYamlAsync(
            "aetheus-demo", Yaml, 7, "schedule", Arg.Any<CancellationToken>(), "main", "main", 3);
        await _userNotifications.DidNotReceiveWithAnyArgs().RecordProjectEventAsync(default!, default!, TestContext.Current.CancellationToken);
    }

    /// <summary>Recette R-20: one file of another project's name never stops a brand-new name of the same commit.</summary>
    [Fact]
    public async Task Handle_ANewUnknownNameBesideAnotherProjectsName_IsStillCreated()
    {
        const string NewYaml = "name: brand-new\ntrigger: schedule\nsource_branch: main\nstages: []";
        _cli.GetTreeAsync(DiskPath, Commit, ".pipeline", Arg.Any<CancellationToken>())
            .Returns([
                new GitLightTreeEntryDto { Name = "aetheus-demo.yaml", Type = GitTreeEntryType.Blob },
                new GitLightTreeEntryDto { Name = "brand-new.yaml", Type = GitTreeEntryType.Blob }]);
        _cli.GetBlobAsync(DiskPath, Commit, ".pipeline/aetheus-demo.yaml", Arg.Any<CancellationToken>())
            .Returns(new GitLightBlobDto { Path = ".pipeline/aetheus-demo.yaml", Content = Yaml });
        _cli.GetBlobAsync(DiskPath, Commit, ".pipeline/brand-new.yaml", Arg.Any<CancellationToken>())
            .Returns(new GitLightBlobDto { Path = ".pipeline/brand-new.yaml", Content = NewYaml });
        _pipelineService.IsPipelineNameOwnedByAnotherProjectAsync("aetheus-demo", 7, Arg.Any<CancellationToken>())
            .Returns(true);

        await _sut.HandleAsync(Moved("main"), TestContext.Current.CancellationToken);

        await _pipelineService.Received(1).UpsertPipelineFromYamlAsync(
            "brand-new", NewYaml, 7, "schedule", Arg.Any<CancellationToken>(), "main", "main", 3);
        await _pipelineService.DidNotReceive().UpsertPipelineFromYamlAsync(
            "aetheus-demo", Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int?>());
    }

    [Fact]
    public async Task Handle_BranchWithoutDefinitions_UpsertsNothing()
    {
        _cli.GetTreeAsync(DiskPath, Commit, ".pipeline", Arg.Any<CancellationToken>()).Returns([]);

        await _sut.HandleAsync(Moved("main"), TestContext.Current.CancellationToken);

        await _pipelineService.DidNotReceiveWithAnyArgs().UpsertPipelineFromYamlAsync(
            default!, default!, default, default!, TestContext.Current.CancellationToken, default, default, default);
    }

    [Fact]
    public async Task Handle_ARefusedUpsert_DoesNotFailTheMoveThatAlreadyHappened()
    {
        GivenDefinition("aetheus-demo.yaml", Yaml);
        _pipelineService.UpsertPipelineFromYamlAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int?>())
            .Returns<PipelineDto>(_ => throw new ConflictException("no resolvable owner"));

        var exception = await Record.ExceptionAsync(() =>
            _sut.HandleAsync(Moved("main"), TestContext.Current.CancellationToken));

        Assert.Null(exception);
    }

    [Fact]
    public async Task Handle_ASyncThatFails_IsNotifiedWithRepositoryRefCommitAndMessage()
    {
        GivenDefinition("aetheus-demo.yaml", Yaml);
        _pipelineService.UpsertPipelineFromYamlAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int?>())
            .Returns<PipelineDto>(_ => throw new ConflictException("no resolvable owner"));

        await _sut.HandleAsync(Moved("main"), TestContext.Current.CancellationToken);

        await _userNotifications.Received(1).RecordProjectEventAsync(
            "pipeline.launch-refused",
            // R-8: a file that cannot be synchronized is reported on its own (its file name, then the repository
            // in the message), so the other files of the commit are still synchronized.
            Arg.Is<string>(payload => payload.Contains("\"PipelineName\":\"aetheus-demo.yaml\"")
                && payload.Contains("for repository Repo")
                && payload.Contains("\"ProjectId\":7")
                && payload.Contains("push:main@0123456789ab")
                && payload.Contains("no resolvable owner")),
            Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<string?>());
    }

    [Fact]
    public async Task Handle_AGitReadThatFails_IsNotifiedToo()
    {
        _cli.GetTreeAsync(DiskPath, Commit, ".pipeline", Arg.Any<CancellationToken>())
            .Returns<List<GitLightTreeEntryDto>>(_ => throw new InvalidOperationException("git worktree busy"));

        await _sut.HandleAsync(Moved("main"), TestContext.Current.CancellationToken);

        await _userNotifications.Received(1).RecordProjectEventAsync(
            "pipeline.launch-refused", Arg.Is<string>(payload => payload.Contains("git worktree busy")),
            Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<string?>());
    }

    [Fact]
    public async Task Handle_ANotificationThatFails_IsLoggedAndNeverRethrown()
    {
        GivenDefinition("aetheus-demo.yaml", Yaml);
        _pipelineService.UpsertPipelineFromYamlAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int?>())
            .Returns<PipelineDto>(_ => throw new ConflictException("no resolvable owner"));
        _userNotifications.RecordProjectEventAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<string?>())
            .Returns<int>(_ => throw new InvalidOperationException("inbox unavailable"));

        var exception = await Record.ExceptionAsync(() =>
            _sut.HandleAsync(Moved("main"), TestContext.Current.CancellationToken));

        Assert.Null(exception);
    }

    [Fact]
    public async Task Handle_ACancelledSync_IsNotSwallowedNorNotified()
    {
        _cli.GetTreeAsync(DiskPath, Commit, ".pipeline", Arg.Any<CancellationToken>())
            .Returns<List<GitLightTreeEntryDto>>(_ => throw new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => _sut.HandleAsync(Moved("main"), TestContext.Current.CancellationToken));

        await _userNotifications.DidNotReceiveWithAnyArgs().RecordProjectEventAsync(default!, default!, TestContext.Current.CancellationToken);
    }
}
