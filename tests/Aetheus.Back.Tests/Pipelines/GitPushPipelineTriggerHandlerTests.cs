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
/// What a git push means for pipelines, now that Git only announces it.
///
/// These assertions came with the behaviour when it moved out of GitSmartHttpService: the same
/// coverage, exercised where the decision now lives. Losing them in the move would have been the
/// worst outcome of the refactor - the trigger path is how every webhook-driven run starts.
/// </summary>
public sealed class GitPushPipelineTriggerHandlerTests
{
    private readonly IPipelineService _pipelineService = Substitute.For<IPipelineService>();
    private readonly IPipelineRunService _runService = Substitute.For<IPipelineRunService>();
    private readonly IPipelineRepository _pipelineRepo = Substitute.For<IPipelineRepository>();
    private readonly IGitLightCliService _cli = Substitute.For<IGitLightCliService>();
    private readonly IUserNotificationService _userNotifications = Substitute.For<IUserNotificationService>();
    private readonly IGitLightService _repositories = Substitute.For<IGitLightService>();
    private readonly GitPushPipelineTriggerHandler _sut;

    public GitPushPipelineTriggerHandlerTests()
    {
        _repositories.GetAccessibleRepositoriesAsync(Arg.Any<List<int>?>(), Arg.Any<CancellationToken>())
            .Returns([new GitLightRepoDto { Id = 1, ProjectId = 7, Slug = "repo", Name = "Repo" }]);
        _sut = new GitPushPipelineTriggerHandler(
            _pipelineService, _runService, _pipelineRepo, _cli, _repositories,
            new PipelineDefinitionSynchronizer(
                _pipelineService, _cli, _repositories,
                new PipelineRunNotificationPublisher(_pipelineRepo, _userNotifications),
                NullLogger<PipelineDefinitionSynchronizer>.Instance),
            NullLogger<GitPushPipelineTriggerHandler>.Instance);
    }

    private static GitPushProcessedEvent Push(string reference, string commit, string defaultBranch = "main") =>
        new(7, 1, "repo", "Repo", defaultBranch, "/srv/git/repo.git", [new GitRefUpdate(reference, commit)]);

    private static GitPushProcessedEvent Push(string reference, string oldCommit, string commit, string defaultBranch) =>
        new(7, 1, "repo", "Repo", defaultBranch, "/srv/git/repo.git", [new GitRefUpdate(reference, commit, oldCommit)]);

    /// <summary>
    /// Definitions are synchronised from the pushed commit BEFORE anything is triggered, so a push
    /// that edits a pipeline runs the edited one - and both use the commit the push actually
    /// accepted, not the branch tip at some later moment.
    /// </summary>
    [Fact]
    public async Task Handle_SyncsDefinitionsFromTheAcceptedCommitThenTriggers()
    {
        const string commit = "0123456789abcdef0123456789abcdef01234567";
        const string yaml = "name: release\ntrigger: webhook\nbranches:\n  - main\nstages: []";
        _cli.GetTreeAsync("/srv/git/repo.git", commit, ".pipeline", Arg.Any<CancellationToken>())
            .Returns([new GitLightTreeEntryDto { Name = "release.yml", Type = GitTreeEntryType.Blob }]);
        _cli.GetBlobAsync("/srv/git/repo.git", commit, ".pipeline/release.yml", Arg.Any<CancellationToken>())
            .Returns(new GitLightBlobDto { Path = ".pipeline/release.yml", Content = yaml });
        _pipelineService.GetWebhookTriggeredPipelinesForProjectAsync(7, Arg.Any<CancellationToken>())
            .Returns([new PipelineDto
            {
                Id = 12, Name = "release", ProjectId = 7,
                TriggerType = PipelineTriggerType.Webhook, YamlDefinition = yaml
            }]);
        _pipelineService.HasActiveRunAsync(12, Arg.Any<CancellationToken>()).Returns(false);

        await _sut.HandleAsync(Push("refs/heads/main", commit) with { PusherUsername = "carol" }, TestContext.Current.CancellationToken);

        // The pusher is handed over so an edited definition becomes hers (RBAC audit, finding 3).
        await _pipelineService.Received(1).UpsertPipelineFromYamlAsync(
            "release", yaml, 7, "webhook", Arg.Any<CancellationToken>(), "main", "main", 1, "carol");
        await _runService.Received(1).TriggerAutomatedRunAsync(
            12, "GitPush",
            Arg.Is<Dictionary<string, string>>(variables =>
                variables["WEBHOOK_REF"] == "refs/heads/main"
                && variables["AETHEUS_SOURCE_COMMIT"] == commit),
            Arg.Any<CancellationToken>());
    }

    /// <summary>Decision 2026-11-10: a push to the mirror of an external repository (accepted by the Git transport,
    /// erased by the next forced fetch) never syncs its <c>.pipeline/</c> into a stored definition.</summary>
    [Fact]
    public async Task Handle_APushToAnExternalMirror_NeverSyncsItsDefinitions()
    {
        const string commit = "0123456789abcdef0123456789abcdef01234567";
        _repositories.GetAccessibleRepositoriesAsync(Arg.Any<List<int>?>(), Arg.Any<CancellationToken>())
            .Returns([new GitLightRepoDto { Id = 1, ProjectId = 7, Slug = "repo", Name = "Repo", IsExternalMirror = true }]);
        _cli.GetTreeAsync("/srv/git/repo.git", commit, ".pipeline", Arg.Any<CancellationToken>())
            .Returns([new GitLightTreeEntryDto { Name = "release.yml", Type = GitTreeEntryType.Blob }]);
        _cli.GetBlobAsync("/srv/git/repo.git", commit, ".pipeline/release.yml", Arg.Any<CancellationToken>())
            .Returns(new GitLightBlobDto { Path = ".pipeline/release.yml", Content = "name: release\nstages: []" });
        _pipelineService.GetWebhookTriggeredPipelinesForProjectAsync(7, Arg.Any<CancellationToken>()).Returns([]);

        await _sut.HandleAsync(Push("refs/heads/main", commit), TestContext.Current.CancellationToken);

        await _cli.DidNotReceive().GetTreeAsync("/srv/git/repo.git", commit, ".pipeline", Arg.Any<CancellationToken>());
        await _pipelineService.DidNotReceiveWithAnyArgs().UpsertPipelineFromYamlAsync(
            default!, default!, default, default!, TestContext.Current.CancellationToken, default, default, default, default);
    }

    /// <summary>
    /// Recette R-49. The production incident of 2026-10-25: a pushed definition whose description holds an
    /// unquoted " : " is not YAML. The push is accepted and the stored pipeline is left alone, but the
    /// project's subscribers are told which file, which commit and the parser's own message, which names
    /// the line.
    /// </summary>
    [Fact]
    public async Task Handle_APushedDefinitionThatIsNotYaml_IsNotStored_AndTheProjectIsToldWhichFileAndLine()
    {
        const string commit = "0123456789abcdef0123456789abcdef01234567";
        const string invalid = "name: aetheus-deploy-prod\ntrigger: manual\nparameters:\n  - name: scope\n    description: Diagnostic : liste\nstages: []\n";
        _cli.GetTreeAsync("/srv/git/repo.git", commit, ".pipeline", Arg.Any<CancellationToken>())
            .Returns([new GitLightTreeEntryDto { Name = "aetheus-deploy-prod.yaml", Type = GitTreeEntryType.Blob }]);
        _cli.GetBlobAsync("/srv/git/repo.git", commit, ".pipeline/aetheus-deploy-prod.yaml", Arg.Any<CancellationToken>())
            .Returns(new GitLightBlobDto { Path = ".pipeline/aetheus-deploy-prod.yaml", Content = invalid });

        var exception = await Record.ExceptionAsync(() =>
            _sut.HandleAsync(Push("refs/heads/main", commit), TestContext.Current.CancellationToken));

        Assert.Null(exception);
        await _pipelineService.DidNotReceiveWithAnyArgs().UpsertPipelineFromYamlAsync(
            default!, default!, default, default!, TestContext.Current.CancellationToken, default, default, default);
        await _userNotifications.Received(1).RecordProjectEventAsync(
            "pipeline.launch-refused",
            Arg.Is<string>(payload =>
                payload.Contains("aetheus-deploy-prod.yaml")
                && payload.Contains("\"ProjectId\":7")
                && payload.Contains("push:main@0123456789ab")
                && payload.Contains("line 5, column")
                && payload.Contains("While scanning a plain scalar value, found invalid mapping")),
            Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<string?>());
    }

    /// <summary>
    /// Recette R-8, the production incident of 2026-11-19: a new definition whose pipeline cannot be created (no
    /// resolvable owner) made the whole sync fail, so the pipelines listed after it kept their old definition. Now
    /// that file alone is reported, with its own message, and every other file is still synchronized.
    /// </summary>
    [Fact]
    public async Task Handle_OneDefinitionThatCannotBeSynchronized_DoesNotStopTheOthers_AndIsReportedOnItsOwn()
    {
        const string commit = "0123456789abcdef0123456789abcdef01234567";
        const string newYaml = "name: aetheus-agent-release-fast\ntrigger: manual\nstages: []";
        const string otherYaml = "name: aetheus-agent\ntrigger: manual\nstages: []";
        _cli.GetTreeAsync("/srv/git/repo.git", commit, ".pipeline", Arg.Any<CancellationToken>())
            .Returns([
                new GitLightTreeEntryDto { Name = "aetheus-agent-release-fast.yaml", Type = GitTreeEntryType.Blob },
                new GitLightTreeEntryDto { Name = "aetheus-agent.yaml", Type = GitTreeEntryType.Blob }]);
        _cli.GetBlobAsync("/srv/git/repo.git", commit, ".pipeline/aetheus-agent-release-fast.yaml", Arg.Any<CancellationToken>())
            .Returns(new GitLightBlobDto { Path = ".pipeline/aetheus-agent-release-fast.yaml", Content = newYaml });
        _cli.GetBlobAsync("/srv/git/repo.git", commit, ".pipeline/aetheus-agent.yaml", Arg.Any<CancellationToken>())
            .Returns(new GitLightBlobDto { Path = ".pipeline/aetheus-agent.yaml", Content = otherYaml });
        _pipelineService.UpsertPipelineFromYamlAsync(
                "aetheus-agent-release-fast", newYaml, 7, "manual", Arg.Any<CancellationToken>(),
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int?>(), Arg.Any<string?>())
            .Returns<Task<PipelineDto>>(_ => throw new ConflictException(
                "Pipeline 'aetheus-agent-release-fast' cannot be synchronized because project 7 has no authenticated pusher or organization owner."));
        _pipelineService.GetWebhookTriggeredPipelinesForProjectAsync(7, Arg.Any<CancellationToken>()).Returns([]);

        var exception = await Record.ExceptionAsync(() =>
            _sut.HandleAsync(Push("refs/heads/main", commit), TestContext.Current.CancellationToken));

        Assert.Null(exception);
        await _pipelineService.Received(1).UpsertPipelineFromYamlAsync(
            "aetheus-agent", otherYaml, 7, "manual", Arg.Any<CancellationToken>(), "main", "main", 1, Arg.Any<string?>());
        await _userNotifications.Received(1).RecordProjectEventAsync(
            "pipeline.launch-refused",
            Arg.Is<string>(payload =>
                payload.Contains("aetheus-agent-release-fast.yaml")
                && payload.Contains("could not be synchronized")
                && payload.Contains("no authenticated pusher or organization owner")
                && payload.Contains("push:main@0123456789ab")),
            Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<string?>());
    }

    /// <summary>
    /// Latest-wins. The replacement is prepared and authorized BEFORE the running one is cancelled,
    /// so a refused run cannot leave the pipeline with nothing running at all.
    /// </summary>
    [Fact]
    public async Task Handle_SupersedeRunning_ReplacesTheActiveRun()
    {
        const string commit = "fedcba9876543210fedcba9876543210fedcba98";
        const string yaml = """
            name: candidate
            trigger: webhook
            branches:
              - develop
            supersede_running: true
            stages: []
            """;
        var pipeline = new PipelineDto
        {
            Id = 24,
            Name = "candidate",
            ProjectId = 7,
            TriggerType = PipelineTriggerType.Webhook,
            YamlDefinition = yaml
        };
        var preparation = new PipelineRunPreparation
        {
            PipelineId = pipeline.Id,
            YamlSnapshot = yaml,
            TargetServerIds = []
        };
        _cli.GetTreeAsync(Arg.Any<string>(), commit, ".pipeline", Arg.Any<CancellationToken>()).Returns([]);
        _pipelineService.GetWebhookTriggeredPipelinesForProjectAsync(7, Arg.Any<CancellationToken>())
            .Returns([pipeline]);
        _pipelineService.HasActiveRunAsync(pipeline.Id, Arg.Any<CancellationToken>()).Returns(true);
        _pipelineRepo.GetActiveRunIdsAsync(pipeline.Id, Arg.Any<CancellationToken>()).Returns([415]);
        _runService.PrepareAutomatedRunAsync(
                pipeline.Id, "GitPush", Arg.Any<Dictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(preparation);
        _runService.CancelRunAsync(415, Arg.Is<PipelineRunCancellation>(c => c.By == PipelineRunCancellation.SystemAuthor), Arg.Any<CancellationToken>()).Returns(true);
        _runService.TriggerPreparedAutomatedRunAsync(
                preparation, "GitPush", Arg.Any<Dictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(new PipelineRunDto { Id = 416, PipelineId = pipeline.Id });

        await _sut.HandleAsync(Push("refs/heads/develop", commit, "develop"), TestContext.Current.CancellationToken);

        await _runService.Received(1).PrepareAutomatedRunAsync(
            pipeline.Id, "GitPush",
            Arg.Is<Dictionary<string, string>>(variables =>
                variables["WEBHOOK_REF"] == "refs/heads/develop"
                && variables["AETHEUS_SOURCE_COMMIT"] == commit),
            Arg.Any<CancellationToken>());
        await _runService.Received(1).CancelRunAsync(415, Arg.Is<PipelineRunCancellation>(c => c.By == PipelineRunCancellation.SystemAuthor), Arg.Any<CancellationToken>());
        // The automated entry point: a refused replacement leaves a failed run carrying the reason.
        await _runService.Received(1).TriggerPreparedAutomatedRunAsync(
            preparation, "GitPush", Arg.Any<Dictionary<string, string>>(), Arg.Any<CancellationToken>());
        await _runService.DidNotReceive().TriggerAutomatedRunAsync(
            Arg.Any<int>(), Arg.Any<string>(), Arg.Any<Dictionary<string, string>?>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// A push already written to disk must not be reported as failed because a trigger did not fire.
    /// The swallow-and-log came with the behaviour and is the reason this handler is dispatched as an
    /// observer rather than strictly.
    /// </summary>
    [Fact]
    public async Task Handle_TriggerFailure_DoesNotPropagate()
    {
        _cli.GetTreeAsync(Arg.Any<string>(), Arg.Any<string>(), ".pipeline", Arg.Any<CancellationToken>())
            .Returns([]);
        _pipelineService.GetWebhookTriggeredPipelinesForProjectAsync(7, Arg.Any<CancellationToken>())
            .Returns<List<PipelineDto>>(_ => throw new InvalidOperationException("pipeline store unavailable"));

        var exception = await Record.ExceptionAsync(() =>
            _sut.HandleAsync(Push("refs/heads/main", "abc"), TestContext.Current.CancellationToken));

        Assert.Null(exception);
    }

    // The push handler skips only a fully known diff whose paths are all ignored; uncertainty must
    // trigger a run.

    private const string DocsOnlyYaml = """
        name: candidate
        trigger: webhook
        branches:
          - develop
        paths_ignore:
          - "**/*.md"
        stages: []
        """;

    private PipelineDto DocsOnlyPipeline() => new()
    {
        Id = 24,
        Name = "candidate",
        ProjectId = 7,
        TriggerType = PipelineTriggerType.Webhook,
        YamlDefinition = DocsOnlyYaml
    };

    private void StubNoDefinitionSync() =>
        _cli.GetTreeAsync(Arg.Any<string>(), Arg.Any<string>(), ".pipeline", Arg.Any<CancellationToken>())
            .Returns([]);

    [Fact]
    public async Task Handle_PathsIgnore_PushTouchingOnlyIgnoredPaths_SkipsTheRun()
    {
        const string oldCommit = "0000000000000000000000000000000000000a";
        const string newCommit = "0000000000000000000000000000000000000b";
        StubNoDefinitionSync();
        _pipelineService.GetWebhookTriggeredPipelinesForProjectAsync(7, Arg.Any<CancellationToken>())
            .Returns([DocsOnlyPipeline()]);
        _cli.GetChangedPathsAsync("/srv/git/repo.git", oldCommit, newCommit, Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<string>?)["README.md", "docs/guide.md"]);

        await _sut.HandleAsync(
            Push("refs/heads/develop", oldCommit, newCommit, "develop"), TestContext.Current.CancellationToken);

        await _runService.DidNotReceive().TriggerAutomatedRunAsync(
            Arg.Any<int>(), Arg.Any<string>(), Arg.Any<Dictionary<string, string>?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_PathsIgnore_NewBranchHasNoRangeToDiff_StillTriggers()
    {
        // git announces all-zero as the previous id for a branch this push creates: there is no range
        // to diff, so the push must build rather than being silently treated as "nothing changed".
        const string allZero = "0000000000000000000000000000000000000000";
        const string newCommit = "0000000000000000000000000000000000000b";
        StubNoDefinitionSync();
        _pipelineService.GetWebhookTriggeredPipelinesForProjectAsync(7, Arg.Any<CancellationToken>())
            .Returns([DocsOnlyPipeline()]);
        _pipelineService.HasActiveRunAsync(24, Arg.Any<CancellationToken>()).Returns(false);

        await _sut.HandleAsync(
            Push("refs/heads/develop", allZero, newCommit, "develop"), TestContext.Current.CancellationToken);

        await _cli.DidNotReceive().GetChangedPathsAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _runService.Received(1).TriggerAutomatedRunAsync(
            24, "GitPush", Arg.Any<Dictionary<string, string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_PathsIgnore_UnreadableDiff_StillTriggers()
    {
        // A repository whose diff cannot be read is unknown, not unchanged: the run must still happen.
        const string oldCommit = "0000000000000000000000000000000000000a";
        const string newCommit = "0000000000000000000000000000000000000b";
        StubNoDefinitionSync();
        _pipelineService.GetWebhookTriggeredPipelinesForProjectAsync(7, Arg.Any<CancellationToken>())
            .Returns([DocsOnlyPipeline()]);
        _pipelineService.HasActiveRunAsync(24, Arg.Any<CancellationToken>()).Returns(false);
        _cli.GetChangedPathsAsync("/srv/git/repo.git", oldCommit, newCommit, Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<string>?>(_ => throw new InvalidOperationException("git worktree busy"));

        await _sut.HandleAsync(
            Push("refs/heads/develop", oldCommit, newCommit, "develop"), TestContext.Current.CancellationToken);

        await _runService.Received(1).TriggerAutomatedRunAsync(
            24, "GitPush", Arg.Any<Dictionary<string, string>>(), Arg.Any<CancellationToken>());
    }

    // Q12 (2026-11-27): the LyraEuropa project holds LyraEuropa.Blazor (its first repository) and LyraEuropa.MCP.

    private const string DevelopYaml = "name: ci\ntrigger: webhook\nbranches:\n  - develop\nstages: []";

    private static PipelineDto DevelopPipeline(int id, int? sourceRepositoryId) => new()
    {
        Id = id,
        Name = "ci-" + id,
        ProjectId = 7,
        TriggerType = PipelineTriggerType.Webhook,
        YamlDefinition = DevelopYaml,
        SourceRepositoryId = sourceRepositoryId
    };

    private void ArrangeTwoRepositories(params PipelineDto[] pipelines)
    {
        StubNoDefinitionSync();
        _repositories.GetAccessibleRepositoriesAsync(Arg.Any<List<int>?>(), Arg.Any<CancellationToken>())
            .Returns([
                new GitLightRepoDto { Id = 2, ProjectId = 7, Slug = "mcp", Name = "MCP" },
                new GitLightRepoDto { Id = 1, ProjectId = 7, Slug = "repo", Name = "Repo" },
                new GitLightRepoDto { Id = 3, ProjectId = 7, Slug = "config", Name = "Config", IsConfiguration = true }
            ]);
        _pipelineService.GetWebhookTriggeredPipelinesForProjectAsync(7, Arg.Any<CancellationToken>()).Returns([.. pipelines]);
        _pipelineService.HasActiveRunAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(false);
    }

    private static GitPushProcessedEvent PushTo(int repositoryId, string slug) =>
        new(7, repositoryId, slug, slug, "develop", $"/srv/git/{slug}.git",
            [new GitRefUpdate("refs/heads/develop", "0123456789abcdef0123456789abcdef01234567")]);

    [Fact]
    public async Task Q12_APushToTheSecondRepository_RunsOnlyThePipelinesThatNameIt()
    {
        ArrangeTwoRepositories(DevelopPipeline(10, sourceRepositoryId: null), DevelopPipeline(11, 1), DevelopPipeline(12, 2));

        await _sut.HandleAsync(PushTo(2, "mcp"), TestContext.Current.CancellationToken);

        await _runService.Received(1).TriggerAutomatedRunAsync(
            12, "GitPush", Arg.Any<Dictionary<string, string>>(), Arg.Any<CancellationToken>());
        await _runService.DidNotReceive().TriggerAutomatedRunAsync(
            10, Arg.Any<string>(), Arg.Any<Dictionary<string, string>?>(), Arg.Any<CancellationToken>());
        await _runService.DidNotReceive().TriggerAutomatedRunAsync(
            11, Arg.Any<string>(), Arg.Any<Dictionary<string, string>?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Q12_APushToThePrimaryRepository_RunsThePipelinesThatNameNoRepository()
    {
        ArrangeTwoRepositories(DevelopPipeline(10, sourceRepositoryId: null), DevelopPipeline(11, 1), DevelopPipeline(12, 2));

        await _sut.HandleAsync(PushTo(1, "repo"), TestContext.Current.CancellationToken);

        await _runService.Received(1).TriggerAutomatedRunAsync(
            10, "GitPush", Arg.Any<Dictionary<string, string>>(), Arg.Any<CancellationToken>());
        await _runService.Received(1).TriggerAutomatedRunAsync(
            11, "GitPush", Arg.Any<Dictionary<string, string>>(), Arg.Any<CancellationToken>());
        await _runService.DidNotReceive().TriggerAutomatedRunAsync(
            12, Arg.Any<string>(), Arg.Any<Dictionary<string, string>?>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Q12 (production 2026-11-28): the LyraEuropa project declares the LyraEuropa.Blazor mirror (28) as
    /// its source; a push to omnieurope-mcp (45) never runs the pipelines that name no repository (oe-ci).</summary>
    [Fact]
    public async Task Q12_APushBesideTheDeclaredMirror_DoesNotRunThePipelinesThatNameNoRepository()
    {
        StubNoDefinitionSync();
        _repositories.GetAccessibleRepositoriesAsync(Arg.Any<List<int>?>(), Arg.Any<CancellationToken>())
            .Returns([
                new GitLightRepoDto { Id = 45, ProjectId = 7, Slug = "mcp", Name = "omnieurope-mcp" },
                new GitLightRepoDto { Id = 28, ProjectId = 7, Slug = "blazor", Name = "LyraEuropa.Blazor", IsExternalMirror = true }
            ]);
        _pipelineService.GetWebhookTriggeredPipelinesForProjectAsync(7, Arg.Any<CancellationToken>())
            .Returns([DevelopPipeline(238, sourceRepositoryId: null), DevelopPipeline(239, 45)]);
        _pipelineService.HasActiveRunAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(false);

        await _sut.HandleAsync(PushTo(45, "mcp"), TestContext.Current.CancellationToken);

        await _runService.DidNotReceive().TriggerAutomatedRunAsync(
            238, Arg.Any<string>(), Arg.Any<Dictionary<string, string>?>(), Arg.Any<CancellationToken>());
        await _runService.Received(1).TriggerAutomatedRunAsync(
            239, "GitPush", Arg.Any<Dictionary<string, string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Q12_APushToTheConfigurationRepository_RunsNoPipeline()
    {
        ArrangeTwoRepositories(DevelopPipeline(10, sourceRepositoryId: null), DevelopPipeline(11, 1));

        await _sut.HandleAsync(PushTo(3, "config"), TestContext.Current.CancellationToken);

        await _runService.DidNotReceive().TriggerAutomatedRunAsync(
            Arg.Any<int>(), Arg.Any<string>(), Arg.Any<Dictionary<string, string>?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Q12_APipelineThatCannotBeTriggered_DoesNotStopTheNextOne()
    {
        ArrangeTwoRepositories(DevelopPipeline(10, sourceRepositoryId: null), DevelopPipeline(11, 1));
        _runService.TriggerAutomatedRunAsync(10, "GitPush", Arg.Any<Dictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns<PipelineRunDto?>(_ => throw new BadRequestException("refused"));

        await _sut.HandleAsync(PushTo(1, "repo"), TestContext.Current.CancellationToken);

        await _runService.Received(1).TriggerAutomatedRunAsync(
            11, "GitPush", Arg.Any<Dictionary<string, string>>(), Arg.Any<CancellationToken>());
    }
}
