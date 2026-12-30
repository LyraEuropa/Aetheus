// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>The rows picked in the fleet grid: the bulk delete asks, for each pipeline, the right of the single delete
/// (Admin on it), and the bulk update only narrows what the caller may already read.</summary>
public sealed class PipelineFleetSelectionControllerTests
{
    private readonly IResourceAuthorizationService _authz = Substitute.For<IResourceAuthorizationService>();
    private readonly IPipelineFleetBulkUpdateService _bulkUpdate = Substitute.For<IPipelineFleetBulkUpdateService>();
    private readonly IPipelineBulkDeleteService _bulkDelete = Substitute.For<IPipelineBulkDeleteService>();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private PipelineFleetController Sut(bool admin = false) => new(
        Substitute.For<IPipelineFleetService>(), _authz, Substitute.For<IPipelineTemplateService>(), _bulkUpdate, _bulkDelete)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    admin ? [new Claim(ClaimTypes.Role, "Admin")] : [new Claim(ClaimTypes.Name, "user")], "test"))
            }
        }
    };

    private void Accessible(List<int>? ids) =>
        _authz.GetAccessibleResourceIdsAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Pipeline, Permission.Read, Arg.Any<CancellationToken>()).Returns(ids);

    [Fact]
    public async Task BulkDelete_AsksTheAdminRightOfTheSingleDeleteForEachPipeline()
    {
        var delegates = new List<Func<int, CancellationToken, Task<bool>>>();
        var expected = new PipelineBulkDeleteResultDto();
        _bulkDelete.DeleteAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Do<Func<int, CancellationToken, Task<bool>>>(delegates.Add), Arg.Any<CancellationToken>())
            .Returns(expected);
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Pipeline, 7, Permission.Admin, Arg.Any<CancellationToken>()).Returns(true);
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Pipeline, 8, Permission.Admin, Arg.Any<CancellationToken>()).Returns(false);

        var result = await Sut().BulkDelete(new PipelineBulkDeleteRequest { PipelineIds = [7, 8] }, _ct);

        Assert.Same(expected, Assert.IsType<OkObjectResult>(result.Result).Value);
        var canDelete = Assert.Single(delegates);
        Assert.True(await canDelete(7, _ct));
        Assert.False(await canDelete(8, _ct));
        // Write is not enough: the single delete asks for Admin.
        await _authz.DidNotReceive().HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Pipeline, Arg.Any<int?>(), Permission.Write, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BulkDelete_AnEmptyListIsRefused()
    {
        var result = await Sut().BulkDelete(new PipelineBulkDeleteRequest(), _ct);

        Assert.IsType<BadRequestObjectResult>(result.Result);
        await _bulkDelete.DidNotReceiveWithAnyArgs().DeleteAsync(default!, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task BulkDelete_MoreThanTheLimitIsRefused()
    {
        var ids = Enumerable.Range(1, PipelineBulkDeleteRequest.MaxPipelines + 1).ToList();

        var result = await Sut().BulkDelete(new PipelineBulkDeleteRequest { PipelineIds = ids }, _ct);

        Assert.IsType<BadRequestObjectResult>(result.Result);
        await _bulkDelete.DidNotReceiveWithAnyArgs().DeleteAsync(default!, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task BulkDelete_TheLimitItselfIsAccepted_ANonPositiveIdIsNot()
    {
        _bulkDelete.DeleteAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<Func<int, CancellationToken, Task<bool>>>(), Arg.Any<CancellationToken>())
            .Returns(new PipelineBulkDeleteResultDto());

        var atLimit = await Sut().BulkDelete(
            new PipelineBulkDeleteRequest { PipelineIds = [.. Enumerable.Range(1, PipelineBulkDeleteRequest.MaxPipelines)] }, _ct);
        var withZero = await Sut().BulkDelete(new PipelineBulkDeleteRequest { PipelineIds = [3, 0] }, _ct);

        Assert.IsType<OkObjectResult>(atLimit.Result);
        Assert.IsType<BadRequestObjectResult>(withZero.Result);
    }

    [Fact]
    public async Task BulkUpdate_ASelectionNarrowsTheReadablePipelinesNeverWidensThem()
    {
        Accessible([1, 2, 3]);
        _authz.GetVisibleOrganizationIdsAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>()).Returns([9]);
        _bulkUpdate.UpdateGenericTemplatesAsync(Arg.Any<int?>(), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<Func<int, CancellationToken, Task<bool>>>(), Arg.Any<CancellationToken>()).Returns(new PipelineFleetBulkUpdateResultDto());

        await Sut().ApplyGenericTemplatesUpdate(new PipelineFleetBulkUpdateRequest { PipelineIds = [2, 5] }, _ct);

        await _bulkUpdate.Received(1).UpdateGenericTemplatesAsync(
            Arg.Is<int?>(project => project == null), Arg.Is<IReadOnlyCollection<int>?>(ids => ids!.Count == 1 && ids.Contains(9)),
            Arg.Is<IReadOnlyCollection<int>?>(ids => ids!.Count == 1 && ids.Contains(2)),
            Arg.Any<Func<int, CancellationToken, Task<bool>>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BulkUpdate_ForACallerReadingEverything_TheSelectionIsTheScope()
    {
        Accessible(null);
        _bulkUpdate.UpdateGenericTemplatesAsync(Arg.Any<int?>(), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<Func<int, CancellationToken, Task<bool>>>(), Arg.Any<CancellationToken>()).Returns(new PipelineFleetBulkUpdateResultDto());

        await Sut(admin: true).ApplyGenericTemplatesUpdate(new PipelineFleetBulkUpdateRequest { PipelineIds = [4, 4, 6] }, _ct);

        await _bulkUpdate.Received(1).UpdateGenericTemplatesAsync(
            Arg.Is<int?>(project => project == null), Arg.Is<IReadOnlyCollection<int>?>(organizations => organizations == null), Arg.Is<IReadOnlyCollection<int>?>(ids => ids!.Count == 2 && ids.Contains(4) && ids.Contains(6)),
            Arg.Any<Func<int, CancellationToken, Task<bool>>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BulkUpdate_ASelectionOutsideWhatTheCallerReads_MovesNothingAndAsksNobody()
    {
        Accessible([1, 2]);

        var result = await Sut().ApplyGenericTemplatesUpdate(new PipelineFleetBulkUpdateRequest { PipelineIds = [8, 9] }, _ct);

        Assert.Empty(Assert.IsType<PipelineFleetBulkUpdateResultDto>(Assert.IsType<OkObjectResult>(result.Result).Value).Items);
        await _bulkUpdate.DidNotReceiveWithAnyArgs().UpdateGenericTemplatesAsync(default, default, default, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task BulkUpdate_AnEmptySelectionMovesNothing()
    {
        Accessible(null);

        var result = await Sut(admin: true).ApplyGenericTemplatesUpdate(new PipelineFleetBulkUpdateRequest { PipelineIds = [] }, _ct);

        Assert.Empty(Assert.IsType<PipelineFleetBulkUpdateResultDto>(Assert.IsType<OkObjectResult>(result.Result).Value).Items);
        await _bulkUpdate.DidNotReceiveWithAnyArgs().UpdateGenericTemplatesAsync(default, default, default, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task BulkUpdate_MoreThanTheLimitIsRefused()
    {
        Accessible(null);
        var ids = Enumerable.Range(1, PipelineBulkDeleteRequest.MaxPipelines + 1).ToList();

        var result = await Sut(admin: true).ApplyGenericTemplatesUpdate(new PipelineFleetBulkUpdateRequest { PipelineIds = ids }, _ct);

        Assert.IsType<BadRequestObjectResult>(result.Result);
    }
}
