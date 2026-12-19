// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Exceptions;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// Recette R-65: approving an expired approval relaunches what it held back, never answers "expired". An
/// environment approval reopens its failed run at the stage that waited; a rolled-back confirmation resumes its
/// run; any other ended run starts again from its snapshot. The approval right is always checked; a resume or a
/// new run also needs the rights of the resume and rerun endpoints (pipeline.run and Server.Admin on the targets).
/// Rejecting is unchanged.
/// </summary>
public sealed class ExpiredApprovalRelaunchTests
{
    private const int ApprovalId = 7;
    private const int RunId = 10;

    private readonly IPipelineRepository _repo = Substitute.For<IPipelineRepository>();
    private readonly IPipelineRunService _runService = Substitute.For<IPipelineRunService>();
    private readonly IHttpContextAccessor _http = Substitute.For<IHttpContextAccessor>();
    private readonly IHubContext<PipelineHub> _hub = Substitute.For<IHubContext<PipelineHub>>();
    private readonly Aetheus.Back.Components.Audit.IAuditService _audit = Substitute.For<Aetheus.Back.Components.Audit.IAuditService>();
    private readonly PipelineApprovalService _sut;

    public ExpiredApprovalRelaunchTests()
    {
        var clients = Substitute.For<IHubClients>();
        clients.Groups(Arg.Any<IReadOnlyList<string>>()).Returns(Substitute.For<IClientProxy>());
        _hub.Clients.Returns(clients);
        _http.HttpContext.Returns(new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "42"), new Claim(ClaimTypes.Name, "alice")], "test"))
        });
        _sut = new PipelineApprovalService(
            _repo, _repo, _runService, _http, _hub, _audit,
            NullLogger<PipelineApprovalService>.Instance, TimeProvider.System);
    }

    private void Stored(ApprovalStatus status, ApprovalScope scope, PipelineStatus runStatus)
    {
        _repo.FindApprovalAsync(ApprovalId, Arg.Any<CancellationToken>()).Returns(new PipelineApproval
        {
            Id = ApprovalId,
            PipelineRunId = RunId,
            StageName = "deploy",
            Scope = scope,
            EnvironmentId = scope == ApprovalScope.Environment ? 3 : null,
            Status = status
        });
        _repo.GetRunStatusesByIdsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, PipelineStatus> { [RunId] = runStatus });
    }

    private static PipelineRerunPlan Plan(params int[] targets) => new(
        new PipelineRunPreparation
        {
            PipelineId = 1,
            YamlSnapshot = "name: test\nstages: []",
            TargetServerIds = targets
        },
        null, null);

    private static ApprovalDecisionRequest Approve => new() { Decision = ApprovalStatus.Approved, Comments = "go" };

    [Fact]
    public async Task Plan_APendingApproval_IsNoRelaunch()
    {
        Stored(ApprovalStatus.Pending, ApprovalScope.Environment, PipelineStatus.WaitingForApproval);

        Assert.Null(await _sut.PlanExpiredRelaunchAsync(ApprovalId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Plan_AnExpiredEnvironmentApproval_ReopensItsFailedRun_WithTheApprovalRightAlone()
    {
        Stored(ApprovalStatus.TimedOut, ApprovalScope.Environment, PipelineStatus.Failed);
        _runService.CanReopenAfterExpiredApprovalAsync(RunId, Arg.Any<CancellationToken>()).Returns(true);

        var plan = await _sut.PlanExpiredRelaunchAsync(ApprovalId, TestContext.Current.CancellationToken);

        Assert.Equal(new ExpiredApprovalRelaunch(ExpiredApprovalRelaunchKind.ReopenRun, RunId, null), plan);
    }

    [Fact]
    public async Task Plan_AnExpiredConfirmationWhoseRunAwaitsAResume_ResumesIt_OnTheRunsTargets()
    {
        Stored(ApprovalStatus.TimedOut, ApprovalScope.Pipeline, PipelineStatus.AwaitingResume);
        _runService.GetRetryTargetServerIdsAsync(RunId, Arg.Any<CancellationToken>()).Returns(new List<int> { 5 });

        var plan = await _sut.PlanExpiredRelaunchAsync(ApprovalId, TestContext.Current.CancellationToken);

        Assert.Equal(ExpiredApprovalRelaunchKind.ResumeRun, plan!.Kind);
        Assert.Equal([5], plan.TargetServerIds!);
    }

    [Fact]
    public async Task Plan_AnEndedRunThatCannotGoOn_StartsANewRunOfTheSameSnapshot()
    {
        Stored(ApprovalStatus.TimedOut, ApprovalScope.Environment, PipelineStatus.Failed);
        _runService.CanReopenAfterExpiredApprovalAsync(RunId, Arg.Any<CancellationToken>()).Returns(false);
        _runService.PrepareRerunAsync(RunId, RerunMode.SnapshotSameCommit, Arg.Any<CancellationToken>()).Returns(Plan(5, 6));

        var plan = await _sut.PlanExpiredRelaunchAsync(ApprovalId, TestContext.Current.CancellationToken);

        Assert.Equal(ExpiredApprovalRelaunchKind.NewRun, plan!.Kind);
        Assert.Equal([5, 6], plan.TargetServerIds!);
        Assert.NotNull(plan.Plan);
    }

    [Fact]
    public async Task Plan_ARunStillSettlingItsExpiry_IsNoRelaunchYet()
    {
        Stored(ApprovalStatus.TimedOut, ApprovalScope.Pipeline, PipelineStatus.Running);

        Assert.Null(await _sut.PlanExpiredRelaunchAsync(ApprovalId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Relaunch_Reopen_ApprovesAndReopensTheRun_AndPointsAtIt()
    {
        Stored(ApprovalStatus.TimedOut, ApprovalScope.Environment, PipelineStatus.Failed);
        _runService.ReopenAfterExpiredApprovalAsync(ApprovalId, RunId, 42, "go", Arg.Any<CancellationToken>()).Returns(true);

        var decided = await _sut.RelaunchExpiredAsync(ApprovalId, Approve,
            new ExpiredApprovalRelaunch(ExpiredApprovalRelaunchKind.ReopenRun, RunId, null), TestContext.Current.CancellationToken);

        Assert.Equal(RunId, decided.RelaunchedRunId);
        await _runService.Received(1).ReopenAfterExpiredApprovalAsync(ApprovalId, RunId, 42, "go", Arg.Any<CancellationToken>());
        await _audit.Received(1).LogAsync("ApprovalDecision", "PipelineApproval", ApprovalId,
            Arg.Is<string>(text => text.Contains("run reopened", StringComparison.Ordinal)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Relaunch_Resume_ResumesTheRunInTheApproversName()
    {
        Stored(ApprovalStatus.TimedOut, ApprovalScope.Pipeline, PipelineStatus.AwaitingResume);

        var decided = await _sut.RelaunchExpiredAsync(ApprovalId, Approve,
            new ExpiredApprovalRelaunch(ExpiredApprovalRelaunchKind.ResumeRun, RunId, [5]), TestContext.Current.CancellationToken);

        Assert.Equal(RunId, decided.RelaunchedRunId);
        await _runService.Received(1).ResumeAwaitingRunAsync(RunId, "alice", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Relaunch_NewRun_StartsItOncePerApproval_AndPointsAtTheNewRun()
    {
        Stored(ApprovalStatus.TimedOut, ApprovalScope.Environment, PipelineStatus.Failed);
        var plan = Plan(5);
        _runService.TriggerPreparedRunAsync(plan.Preparation, null, null, Arg.Any<CancellationToken>(), "approval-7-relaunch")
            .Returns(new PipelineRunDto { Id = 99, BuildNumber = 12 });

        var decided = await _sut.RelaunchExpiredAsync(ApprovalId, Approve,
            new ExpiredApprovalRelaunch(ExpiredApprovalRelaunchKind.NewRun, RunId, [5], plan), TestContext.Current.CancellationToken);

        Assert.Equal(99, decided.RelaunchedRunId);
    }

    [Fact]
    public async Task Relaunch_AReopenTheRunNoLongerAllows_IsAConflict_NotASilentSuccess()
    {
        Stored(ApprovalStatus.TimedOut, ApprovalScope.Environment, PipelineStatus.Failed);
        _runService.ReopenAfterExpiredApprovalAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(false);

        await Assert.ThrowsAsync<ConflictException>(() => _sut.RelaunchExpiredAsync(ApprovalId, Approve,
            new ExpiredApprovalRelaunch(ExpiredApprovalRelaunchKind.ReopenRun, RunId, null), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Relaunch_AReject_RelaunchesNothing()
    {
        Stored(ApprovalStatus.TimedOut, ApprovalScope.Environment, PipelineStatus.Failed);

        await Assert.ThrowsAsync<BadRequestException>(() => _sut.RelaunchExpiredAsync(ApprovalId,
            new ApprovalDecisionRequest { Decision = ApprovalStatus.Rejected },
            new ExpiredApprovalRelaunch(ExpiredApprovalRelaunchKind.ReopenRun, RunId, null), TestContext.Current.CancellationToken));
        await _runService.DidNotReceiveWithAnyArgs().ReopenAfterExpiredApprovalAsync(default, default, default, default, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Decide_AnExpiredApprovalThatCannotBeRelaunchedYet_SaysWhy_InsteadOfExpired()
    {
        Stored(ApprovalStatus.TimedOut, ApprovalScope.Pipeline, PipelineStatus.Running);

        var refusal = await Assert.ThrowsAsync<ConflictException>(() =>
            _sut.DecideApprovalAsync(ApprovalId, Approve, TestContext.Current.CancellationToken));

        Assert.Contains("approve again once it has ended", refusal.Message, StringComparison.Ordinal);
    }
}

/// <summary>R-65: the decide endpoint keeps every right on the relaunch of an expired approval.</summary>
public sealed class ExpiredApprovalRelaunchControllerTests
{
    private readonly IPipelineRunService _runService = Substitute.For<IPipelineRunService>();
    private readonly IPipelineApprovalService _approvals = Substitute.For<IPipelineApprovalService>();
    private readonly IResourceAuthorizationService _authz = Substitute.For<IResourceAuthorizationService>();
    private readonly PipelinesController _sut;

    public ExpiredApprovalRelaunchControllerTests()
    {
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<ResourceType>(), Arg.Any<int?>(), Arg.Any<Permission>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _approvals.GetApprovalScopeAsync(7, Arg.Any<CancellationToken>()).Returns(new PipelineApprovalScope(1, 3, null));
        var service = Substitute.For<IPipelineService>();
        _sut = new PipelinesController(
            service, _runService, _approvals, Substitute.For<IPipelineArtifactService>(), Substitute.For<IPipelineWebhookService>(),
            new PipelineOwnerAuthorization(service, _authz), _authz, Substitute.For<IPipelineRunToEndPolicy>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([], "test")) }
            }
        };
    }

    private static ApprovalDecisionRequest Approve => new() { Decision = ApprovalStatus.Approved };

    [Fact]
    public async Task AnExpiredApproval_IsRelaunched_WhenTheApproverHasEveryRight()
    {
        var relaunch = new ExpiredApprovalRelaunch(ExpiredApprovalRelaunchKind.ResumeRun, 10, [5]);
        _approvals.PlanExpiredRelaunchAsync(7, Arg.Any<CancellationToken>()).Returns(relaunch);
        _approvals.RelaunchExpiredAsync(7, Arg.Any<ApprovalDecisionRequest>(), relaunch, Arg.Any<CancellationToken>())
            .Returns(new PipelineApprovalDto { Id = 7, RelaunchedRunId = 10 });

        var response = await _sut.DecideApproval(7, Approve, TestContext.Current.CancellationToken);

        Assert.Equal(10, Assert.IsType<PipelineApprovalDto>(Assert.IsType<OkObjectResult>(response.Result).Value).RelaunchedRunId);
        await _approvals.DidNotReceiveWithAnyArgs().DecideApprovalAsync(default, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ARelaunchOnServersTheApproverDoesNotAdminister_IsForbidden()
    {
        _approvals.PlanExpiredRelaunchAsync(7, Arg.Any<CancellationToken>())
            .Returns(new ExpiredApprovalRelaunch(ExpiredApprovalRelaunchKind.NewRun, 10, [5]));
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Server, 5, Permission.Admin, Arg.Any<CancellationToken>())
            .Returns(false);

        var response = await _sut.DecideApproval(7, Approve, TestContext.Current.CancellationToken);

        Assert.IsType<ForbidResult>(response.Result);
        await _approvals.DidNotReceiveWithAnyArgs().RelaunchExpiredAsync(default, default!, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ARelaunchWithoutTheRightToRunThePipeline_IsForbidden()
    {
        _approvals.PlanExpiredRelaunchAsync(7, Arg.Any<CancellationToken>())
            .Returns(new ExpiredApprovalRelaunch(ExpiredApprovalRelaunchKind.ResumeRun, 10, [5]));
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), PermissionKeys.PipelineRun, 1, Arg.Any<CancellationToken>())
            .Returns(false);

        var response = await _sut.DecideApproval(7, Approve, TestContext.Current.CancellationToken);

        Assert.IsType<ForbidResult>(response.Result);
        await _approvals.DidNotReceiveWithAnyArgs().RelaunchExpiredAsync(default, default!, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AnApproverWithoutTheApprovalRight_RelaunchesNothing()
    {
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), PermissionKeys.PipelineApprovalDecide, 1, Arg.Any<CancellationToken>())
            .Returns(false);

        var response = await _sut.DecideApproval(7, Approve, TestContext.Current.CancellationToken);

        Assert.IsType<ForbidResult>(response.Result);
        await _approvals.DidNotReceiveWithAnyArgs().PlanExpiredRelaunchAsync(default, TestContext.Current.CancellationToken);
        await _approvals.DidNotReceiveWithAnyArgs().RelaunchExpiredAsync(default, default!, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AReopenNeedsTheApprovalRightAlone()
    {
        var relaunch = new ExpiredApprovalRelaunch(ExpiredApprovalRelaunchKind.ReopenRun, 10, null);
        _approvals.PlanExpiredRelaunchAsync(7, Arg.Any<CancellationToken>()).Returns(relaunch);
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), PermissionKeys.PipelineRun, 1, Arg.Any<CancellationToken>())
            .Returns(false);
        _approvals.RelaunchExpiredAsync(7, Arg.Any<ApprovalDecisionRequest>(), relaunch, Arg.Any<CancellationToken>())
            .Returns(new PipelineApprovalDto { Id = 7, RelaunchedRunId = 10 });

        var response = await _sut.DecideApproval(7, Approve, TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(response.Result);
    }
}
