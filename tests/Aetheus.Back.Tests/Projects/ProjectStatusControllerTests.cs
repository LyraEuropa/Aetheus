// SPDX-License-Identifier: EUPL-1.2
using System.Reflection;
using System.Security.Claims;
using Aetheus.Back.Components.Projects;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;

namespace Aetheus.Back.Tests.Projects;

/// <summary>The status API filters by the Project Read permission the project pages check, answers 404 for a
/// project the caller may not read (without telling it exists), and exposes GET actions only.</summary>
public sealed class ProjectStatusControllerTests
{
    private readonly IProjectStatusService _service = Substitute.For<IProjectStatusService>();
    private readonly IResourceAuthorizationService _authz = Substitute.For<IResourceAuthorizationService>();

    private ProjectStatusController Controller() => new(_service, _authz)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "reader")], "test"))
            }
        }
    };

    [Fact]
    public async Task TheList_IsFilteredToTheProjectsTheCallerMayRead()
    {
        _authz.GetAccessibleResourceIdsAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Project, Permission.Read, Arg.Any<CancellationToken>())
            .Returns([2, 5]);
        _service.GetStatusesAsync(Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns([new ProjectStatusSnapshotDto { Id = 2 }, new ProjectStatusSnapshotDto { Id = 5 }]);

        var result = await Controller().GetStatuses(3, TestContext.Current.CancellationToken);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(2, Assert.IsType<IReadOnlyList<ProjectStatusSnapshotDto>>(ok.Value, exactMatch: false).Count);
        await _service.Received(1).GetStatusesAsync(
            Arg.Is<IReadOnlyCollection<int>?>(ids => ids != null && ids.SequenceEqual(new[] { 2, 5 })), 3, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ACallerWhoMayReadNoProject_GetsAnEmptyList_WithoutAnyRead()
    {
        _authz.GetAccessibleResourceIdsAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Project, Permission.Read, Arg.Any<CancellationToken>())
            .Returns(new List<int>());

        var result = await Controller().GetStatuses(null, TestContext.Current.CancellationToken);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Empty(Assert.IsType<ProjectStatusSnapshotDto[]>(ok.Value));
        await _service.DidNotReceive().GetStatusesAsync(Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ASiteAdmin_ReadsEveryProject()
    {
        _authz.GetAccessibleResourceIdsAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Project, Permission.Read, Arg.Any<CancellationToken>())
            .Returns((List<int>?)null);
        _service.GetStatusesAsync(null, null, Arg.Any<CancellationToken>()).Returns([]);

        var result = await Controller().GetStatuses(null, TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result.Result);
        await _service.Received(1).GetStatusesAsync(null, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AProjectTheCallerMayNotRead_Is404_AndIsNeverRead()
    {
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Project, 7, Permission.Read, Arg.Any<CancellationToken>())
            .Returns(false);

        var result = await Controller().GetStatus(7, null, TestContext.Current.CancellationToken);

        Assert.IsType<NotFoundResult>(result.Result);
        await _service.DidNotReceive().GetStatusAsync(Arg.Any<int>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AReadableProjectThatDoesNotExist_Is404Too()
    {
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Project, 8, Permission.Read, Arg.Any<CancellationToken>())
            .Returns(true);
        _service.GetStatusAsync(8, null, Arg.Any<CancellationToken>()).Returns((ProjectStatusSnapshotDto?)null);

        var result = await Controller().GetStatus(8, null, TestContext.Current.CancellationToken);

        Assert.IsType<NotFoundResult>(result.Result);
    }

    [Fact]
    public async Task AReadableProject_IsReturned()
    {
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Project, 8, Permission.Read, Arg.Any<CancellationToken>())
            .Returns(true);
        _service.GetStatusAsync(8, 20, Arg.Any<CancellationToken>()).Returns(new ProjectStatusSnapshotDto { Id = 8 });

        var result = await Controller().GetStatus(8, 20, TestContext.Current.CancellationToken);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(8, Assert.IsType<ProjectStatusSnapshotDto>(ok.Value).Id);
    }

    [Fact]
    public void TheController_IsAuthorizedAtClassLevel_AndExposesGetActionsOnly()
    {
        Assert.NotNull(typeof(ProjectStatusController).GetCustomAttribute<AuthorizeAttribute>());
        var actions = typeof(ProjectStatusController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.NotEmpty(actions);
        Assert.All(actions, action => Assert.All(
            action.GetCustomAttributes<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>(),
            verb => Assert.Equal(["GET"], verb.HttpMethods)));
    }
}
