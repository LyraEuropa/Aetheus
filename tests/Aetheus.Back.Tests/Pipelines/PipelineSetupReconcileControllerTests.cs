// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;
using Aetheus.Shared.Components.Pipelines;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>The merge into the pipelines a project already holds takes the rights of the editor's save on each pipeline; a dry run
/// writes nothing.</summary>
public sealed class PipelineSetupReconcileControllerTests
{
    private static readonly PipelineDto Held = new() { Id = 1, Name = "oe-candidate", ProjectId = 7 };

    private readonly IResourceAuthorizationService _authz = Substitute.For<IResourceAuthorizationService>();
    private readonly IPipelineOwnerAuthorization _owner = Substitute.For<IPipelineOwnerAuthorization>();
    private readonly IPipelineSetupReconcileService _reconcile = Substitute.For<IPipelineSetupReconcileService>();
    private readonly PipelineSetupReconcileController _sut;
    private readonly PipelineSetupReconcilePlan _plan = new(
        new PipelineSetupReconcileItemDto
        {
            PipelineName = "oe-candidate",
            Outcome = PipelineSetupReconcileOutcome.Updated,
            Changes = [new PipelineSetupReconcileChangeDto { Kind = PipelineSetupReconcileChangeKind.EnableFlag, Name = "APPLICATION_QA_ENABLED", Value = "true" }]
        },
        Held, "yaml");

    public PipelineSetupReconcileControllerTests()
    {
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<ResourceType>(), Arg.Any<int?>(), Arg.Any<Permission>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _authz.CanCreateInProjectAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<ResourceType>(), Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns(true);
        _owner.CanOwnAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns(true);
        _reconcile.PlanAsync(Arg.Any<PipelineSetupReconcileRequest>(), Arg.Any<CancellationToken>()).Returns([_plan]);
        _reconcile.ApplyAsync(_plan, Arg.Any<CancellationToken>()).Returns(_plan.Item);
        _sut = new PipelineSetupReconcileController(_reconcile, _owner, _authz)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity("test")) } }
        };
    }

    private static PipelineSetupReconcileRequest Request(bool dryRun = false) => new() { ProjectId = 7, DryRun = dryRun, Targets = [new() { PipelineName = "oe-candidate", TemplateName = "application-candidate" }] };

    private static PipelineSetupReconcileResultDto Result(ActionResult<PipelineSetupReconcileResultDto> response) =>
        Assert.IsType<PipelineSetupReconcileResultDto>(Assert.IsType<OkObjectResult>(response.Result).Value);

    [Fact]
    public async Task WithEveryRight_ThePipelineIsUpdated()
    {
        var result = Result(await _sut.Reconcile(Request(), TestContext.Current.CancellationToken));

        Assert.Equal(PipelineSetupReconcileOutcome.Updated, Assert.Single(result.Items).Outcome);
        await _reconcile.Received(1).ApplyAsync(_plan, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ADryRun_AnswersWhatWouldChange_AndWritesNothing()
    {
        var result = Result(await _sut.Reconcile(Request(dryRun: true), TestContext.Current.CancellationToken));

        Assert.Equal(PipelineSetupReconcileOutcome.Updated, Assert.Single(result.Items).Outcome);
        await _reconcile.DidNotReceiveWithAnyArgs().ApplyAsync(default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task WithoutWriteOnTheProject_ItIsForbidden_AndNothingIsPlanned()
    {
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Project, 7, Permission.Write, Arg.Any<CancellationToken>()).Returns(false);

        var response = await _sut.Reconcile(Request(), TestContext.Current.CancellationToken);

        Assert.IsType<ForbidResult>(response.Result);
        await _reconcile.DidNotReceiveWithAnyArgs().PlanAsync(default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task APipelineTheCallerMayNotChange_IsSkippedAsForbidden_NotWritten()
    {
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Pipeline, 1, Permission.Write, Arg.Any<CancellationToken>()).Returns(false);

        var item = Assert.Single(Result(await _sut.Reconcile(Request(), TestContext.Current.CancellationToken)).Items);

        Assert.Equal(PipelineSetupReconcileSkipReason.Forbidden, item.SkipReason);
        Assert.Empty(item.Changes);
        await _reconcile.DidNotReceiveWithAnyArgs().ApplyAsync(default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task R24_RecordingTheServerInALibraryTheCallerMayNotWrite_IsSkippedAsForbidden_NotWritten()
    {
        var recording = _plan with { ServerRecord = new PipelineSetupReconcileServerRecord(31, "oe.prod", "vps1", Replace: false) };
        _reconcile.PlanAsync(Arg.Any<PipelineSetupReconcileRequest>(), Arg.Any<CancellationToken>()).Returns([recording]);
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.VariableLibrary, 31, Permission.Write, Arg.Any<CancellationToken>()).Returns(false);

        var item = Assert.Single(Result(await _sut.Reconcile(Request(), TestContext.Current.CancellationToken)).Items);

        Assert.Equal(PipelineSetupReconcileSkipReason.Forbidden, item.SkipReason);
        await _reconcile.DidNotReceiveWithAnyArgs().ApplyAsync(default!, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(PipelineSetupReconcileSkipReason.UnsupportedLayout, "line 3: a flow mapping")]
    [InlineData(PipelineSetupReconcileSkipReason.OtherTemplate, null)]
    public async Task ASkippedPipelineTheCallerMayNotChange_ToldNothingAboutItsDefinition(PipelineSetupReconcileSkipReason reason, string? detail)
    {
        var skipped = new PipelineSetupReconcilePlan(
            new PipelineSetupReconcileItemDto
            {
                PipelineName = "oe-candidate",
                Outcome = PipelineSetupReconcileOutcome.Skipped,
                SkipReason = reason,
                Detail = detail
            },
            Held, null);
        _reconcile.PlanAsync(Arg.Any<PipelineSetupReconcileRequest>(), Arg.Any<CancellationToken>()).Returns([skipped]);
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Pipeline, 1, Permission.Write, Arg.Any<CancellationToken>()).Returns(false);

        var item = Assert.Single(Result(await _sut.Reconcile(Request(), TestContext.Current.CancellationToken)).Items);

        Assert.Equal(PipelineSetupReconcileSkipReason.Forbidden, item.SkipReason);
        Assert.Null(item.Detail);
    }

    [Fact]
    public async Task AnUnchangedPipelineTheCallerMayNotChange_IsNotToldToBeInLine()
    {
        var unchanged = new PipelineSetupReconcilePlan(
            new PipelineSetupReconcileItemDto { PipelineName = "oe-candidate", Outcome = PipelineSetupReconcileOutcome.Unchanged }, Held, null);
        _reconcile.PlanAsync(Arg.Any<PipelineSetupReconcileRequest>(), Arg.Any<CancellationToken>()).Returns([unchanged]);
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Pipeline, 1, Permission.Write, Arg.Any<CancellationToken>()).Returns(false);

        var item = Assert.Single(Result(await _sut.Reconcile(Request(), TestContext.Current.CancellationToken)).Items);

        Assert.Equal(PipelineSetupReconcileOutcome.Skipped, item.Outcome);
        Assert.Equal(PipelineSetupReconcileSkipReason.Forbidden, item.SkipReason);
    }

    [Fact]
    public async Task ASkippedPipelineTheCallerMayChange_KeepsItsDetail()
    {
        var skipped = new PipelineSetupReconcilePlan(
            new PipelineSetupReconcileItemDto
            {
                PipelineName = "oe-candidate",
                Outcome = PipelineSetupReconcileOutcome.Skipped,
                SkipReason = PipelineSetupReconcileSkipReason.UnsupportedLayout,
                Detail = "line 3: a flow mapping"
            },
            Held, null);
        _reconcile.PlanAsync(Arg.Any<PipelineSetupReconcileRequest>(), Arg.Any<CancellationToken>()).Returns([skipped]);
        _reconcile.ApplyAsync(skipped, Arg.Any<CancellationToken>()).Returns(skipped.Item);

        var item = Assert.Single(Result(await _sut.Reconcile(Request(), TestContext.Current.CancellationToken)).Items);

        Assert.Equal(PipelineSetupReconcileSkipReason.UnsupportedLayout, item.SkipReason);
        Assert.Equal("line 3: a flow mapping", item.Detail);
    }
}
