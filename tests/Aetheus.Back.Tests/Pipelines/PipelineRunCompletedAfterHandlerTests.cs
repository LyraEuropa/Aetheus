// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Pipelines.Events;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Exceptions;
using Aetheus.Shared.Components.Pipelines;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>Recette R-40: the end of a run starts the pipelines of its organization that declare <c>trigger: after</c> on it,
/// once per upstream run, never across organizations, with the cycle and depth guard and <c>supersede_running</c>.</summary>
public sealed class PipelineRunCompletedAfterHandlerTests
{
    private const int UpstreamRunId = 99;
    private const int Organization = 1;

    private readonly IPipelineRepository _repo = Substitute.For<IPipelineRepository>();
    private readonly IPipelineAfterTriggerRepository _after = Substitute.For<IPipelineAfterTriggerRepository>();
    private readonly IPipelineAutoTriggerRepository _auto = Substitute.For<IPipelineAutoTriggerRepository>();
    private readonly IPipelineRunService _runService = Substitute.For<IPipelineRunService>();
    private readonly PipelineRunCompletedAfterHandler _sut;

    public PipelineRunCompletedAfterHandlerTests()
    {
        _sut = new PipelineRunCompletedAfterHandler(_repo, _after, _auto, _runService, NullLogger<PipelineRunCompletedAfterHandler>.Instance);
        _runService.TriggerChainedRunAsync(Arg.Any<int>(), Arg.Any<Dictionary<string, string>>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(PipelineChainedRunOutcome.Started(new PipelineRunDto { Id = 500 }));
        _after.GetRunPipelineAsync(UpstreamRunId, Arg.Any<CancellationToken>())
            .Returns(new PipelineAfterIdentity(10, "atlas-nightly", 3, "Atlas", Organization));
        _after.GetFollowersAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        _repo.GetPipelineRunWithPipelineAsync(UpstreamRunId, Arg.Any<CancellationToken>()).Returns(new PipelineRun
        {
            Id = UpstreamRunId,
            BuildNumber = 12,
            PipelineId = 10,
            AdditionalVariablesJson = "{}",
            Pipeline = new Pipeline { Id = 10, Name = "atlas-nightly" }
        });
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string FollowerYaml(string project = "Atlas", string pipeline = "atlas-nightly", string? when = null, bool supersede = false) =>
        $"name: f\ntrigger: after\n{(supersede ? "supersede_running: true\n" : "")}after:\n  project: {project}\n  pipeline: {pipeline}\n"
        + (when is null ? "" : $"  when: {when}\n")
        + "stages:\n  - name: build\n    steps:\n      - name: hello\n        shell: echo hi\n";

    private void GivenFollowers(int organization, params PipelineAfterFollower[] followers) =>
        _after.GetFollowersAsync(organization, Arg.Any<CancellationToken>()).Returns([.. followers]);

    private Task EndAsync(PipelineStatus status = PipelineStatus.Success) =>
        _sut.HandleAsync(new PipelineRunCompletedEvent(UpstreamRunId, status), Ct);

    private Task<PipelineChainedRunOutcome> ReceivedStart(int pipelineId) =>
        _runService.Received(1).TriggerChainedRunAsync(pipelineId, Arg.Any<Dictionary<string, string>>(), Arg.Any<CancellationToken>(),
            PipelineRunCompletedAfterHandler.IdempotencyKey(UpstreamRunId, pipelineId));

    [Fact]
    public async Task AFollowerOfTheSameOrganization_IsStarted_WithItsUpstreamInItsVariables()
    {
        GivenFollowers(Organization, new PipelineAfterFollower(20, "astranya-nightly", "Astranya", FollowerYaml()));

        await EndAsync();

        await _runService.Received(1).TriggerChainedRunAsync(20,
            Arg.Is<Dictionary<string, string>>(vars => vars["UPSTREAM_RUN_ID"] == "99" && vars["UPSTREAM_PIPELINE"] == "atlas-nightly"
                && vars["UPSTREAM_PROJECT"] == "Atlas" && vars["UPSTREAM_STATUS"] == "Success" && vars["UPSTREAM_CHAIN"] == "10"),
            Arg.Any<CancellationToken>(), "after:99:20");
    }

    [Fact]
    public async Task OnlyTheUpstreamsOrganization_IsRead_SoAFollowerOfAnotherOneIsNeverStarted()
    {
        // The same names in organization 2 must not start anything: the followers are read for organization 1 only.
        GivenFollowers(2, new PipelineAfterFollower(30, "foreign", "Elsewhere", FollowerYaml()));

        await EndAsync();

        await _after.Received(1).GetFollowersAsync(Organization, Arg.Any<CancellationToken>());
        await _after.DidNotReceive().GetFollowersAsync(Arg.Is<int>(org => org != Organization), Arg.Any<CancellationToken>());
        await _runService.DidNotReceiveWithAnyArgs().TriggerChainedRunAsync(default, default!, Ct, default);
        await _runService.DidNotReceiveWithAnyArgs().RecordRefusedAutomatedLaunchAsync(default, default!, default!, default!, Ct);
    }

    [Fact]
    public async Task AFollowerOfAnotherPipelineOrProject_IsNotStarted()
    {
        GivenFollowers(Organization,
            new PipelineAfterFollower(21, "x", "Astranya", FollowerYaml(pipeline: "other")),
            new PipelineAfterFollower(22, "y", "Astranya", FollowerYaml(project: "Other")));

        await EndAsync();

        await _runService.DidNotReceiveWithAnyArgs().TriggerChainedRunAsync(default, default!, Ct, default);
    }

    [Theory]
    [InlineData(PipelineStatus.Failed, null, true)]
    [InlineData(PipelineStatus.Cancelled, "completed", true)]
    [InlineData(PipelineStatus.Failed, "success", false)]
    [InlineData(PipelineStatus.Success, "success", true)]
    public async Task When_CompletedStartsOnAnyEnd_SuccessOnlyOnASuccess(PipelineStatus status, string? when, bool started)
    {
        GivenFollowers(Organization, new PipelineAfterFollower(20, "astranya-nightly", "Astranya", FollowerYaml(when: when)));

        await EndAsync(status);

        await _runService.Received(started ? 1 : 0).TriggerChainedRunAsync(20, Arg.Any<Dictionary<string, string>>(), Arg.Any<CancellationToken>(), Arg.Any<string?>());
    }

    [Fact]
    public async Task ARunThatIsNotOver_StartsNothing()
    {
        GivenFollowers(Organization, new PipelineAfterFollower(20, "astranya-nightly", "Astranya", FollowerYaml()));

        await EndAsync(PipelineStatus.Running);

        await _after.DidNotReceiveWithAnyArgs().GetFollowersAsync(default, Ct);
    }

    [Fact]
    public async Task ASecondDeliveryOfTheSameEnd_StartsNothingMore()
    {
        GivenFollowers(Organization, new PipelineAfterFollower(20, "astranya-nightly", "Astranya", FollowerYaml()));
        _repo.FindChildRunIdByIdempotencyKeyAsync(UpstreamRunId, "after:99:20", Arg.Any<CancellationToken>()).Returns(500);

        await EndAsync();

        await _runService.DidNotReceiveWithAnyArgs().TriggerChainedRunAsync(default, default!, Ct, default);
    }

    [Fact]
    public async Task AFollowerAlreadyInTheUpstreamChain_IsRefusedAsACycle_OnTheFollower()
    {
        GivenFollowers(Organization, new PipelineAfterFollower(20, "astranya-nightly", "Astranya", FollowerYaml()));
        _repo.GetPipelineRunWithPipelineAsync(UpstreamRunId, Arg.Any<CancellationToken>()).Returns(new PipelineRun
        {
            Id = UpstreamRunId,
            BuildNumber = 12,
            PipelineId = 10,
            AdditionalVariablesJson = "{\"UPSTREAM_CHAIN\":\"20\"}",
            Pipeline = new Pipeline { Id = 10, Name = "atlas-nightly" }
        });

        await EndAsync();

        await _runService.DidNotReceiveWithAnyArgs().TriggerChainedRunAsync(default, default!, Ct, default);
        await _runService.Received(1).RecordRefusedAutomatedLaunchAsync(20, "after:atlas-nightly#12",
            Arg.Is<string>(reason => reason.Contains("cycle", StringComparison.Ordinal)),
            Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<ProblemDto>?>(), Arg.Any<bool>());
    }

    [Fact]
    public async Task AChainAtTheDepthLimit_IsRefused()
    {
        GivenFollowers(Organization, new PipelineAfterFollower(20, "astranya-nightly", "Astranya", FollowerYaml()));
        _repo.GetPipelineRunWithPipelineAsync(UpstreamRunId, Arg.Any<CancellationToken>()).Returns(new PipelineRun
        {
            Id = UpstreamRunId,
            BuildNumber = 12,
            PipelineId = 10,
            AdditionalVariablesJson = "{\"UPSTREAM_CHAIN\":\"1,2,3,4,5,6,7,8,9\"}",
            Pipeline = new Pipeline { Id = 10, Name = "atlas-nightly" }
        });

        await EndAsync();

        await _runService.DidNotReceiveWithAnyArgs().TriggerChainedRunAsync(default, default!, Ct, default);
        await _runService.Received(1).RecordRefusedAutomatedLaunchAsync(20, Arg.Any<string>(),
            Arg.Is<string>(reason => reason.Contains("limit", StringComparison.Ordinal)),
            Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<ProblemDto>?>(), Arg.Any<bool>());
    }

    [Fact]
    public async Task AnActiveRunOfTheFollower_IsKept_AndTheStartSkipped()
    {
        GivenFollowers(Organization, new PipelineAfterFollower(20, "astranya-nightly", "Astranya", FollowerYaml()));
        _auto.HasActiveRunAsync(20, Arg.Any<CancellationToken>()).Returns(true);

        await EndAsync();

        await _runService.DidNotReceiveWithAnyArgs().TriggerChainedRunAsync(default, default!, Ct, default);
        await _runService.DidNotReceiveWithAnyArgs().CancelRunAsync(default, default!, Ct);
    }

    [Fact]
    public async Task SupersedeRunning_CancelsTheActiveRun_ThenStarts()
    {
        GivenFollowers(Organization, new PipelineAfterFollower(20, "astranya-nightly", "Astranya", FollowerYaml(supersede: true)));
        _auto.HasActiveRunAsync(20, Arg.Any<CancellationToken>()).Returns(true);
        _auto.GetActiveRunIdsAsync(20, Arg.Any<CancellationToken>()).Returns([77]);

        await EndAsync();

        await _runService.Received(1).CancelRunAsync(77, Arg.Any<PipelineRunCancellation>(), Arg.Any<CancellationToken>());
        await ReceivedStart(20);
    }

    [Fact]
    public async Task ARefusedLaunch_IsRecordedOnTheFollower_AndTheNextFollowerStillStarts()
    {
        GivenFollowers(Organization,
            new PipelineAfterFollower(20, "first", "Astranya", FollowerYaml()),
            new PipelineAfterFollower(21, "second", "Astranya", FollowerYaml()));
        _runService.TriggerChainedRunAsync(20, Arg.Any<Dictionary<string, string>>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns<PipelineChainedRunOutcome>(_ => throw new BadRequestException("owner may not run it"));

        await EndAsync();

        await _runService.Received(1).RecordRefusedAutomatedLaunchAsync(20, Arg.Any<string>(),
            Arg.Is<string>(reason => reason.Contains("owner may not run it", StringComparison.Ordinal)),
            Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<ProblemDto>?>(), Arg.Any<bool>());
        await ReceivedStart(21);
    }
}
