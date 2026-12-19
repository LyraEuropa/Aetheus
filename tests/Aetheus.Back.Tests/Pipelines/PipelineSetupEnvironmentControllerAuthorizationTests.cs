// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>User decision 2026-12-11: the wizard's production environment is created with the rights the creation of an
/// environment takes (<c>EnvironmentsController</c>): write on the project, an environment created in it, and write on a server
/// of the project's organization. Nothing is created when one of them is missing.</summary>
public sealed class PipelineSetupEnvironmentControllerAuthorizationTests
{
    private const int ProjectId = 7;
    private const int ServerId = 5;
    private static readonly PipelineSetupEnvironmentRequest Request = new() { ProjectId = ProjectId, Server = "build-host-01.example" };

    private readonly IResourceAuthorizationService _authz = Substitute.For<IResourceAuthorizationService>();
    private readonly IPipelineSetupEnvironmentService _environments = Substitute.For<IPipelineSetupEnvironmentService>();
    private readonly PipelineSetupEnvironmentController _sut;

    public PipelineSetupEnvironmentControllerAuthorizationTests()
    {
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<ResourceType>(), Arg.Any<int?>(), Arg.Any<Permission>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _authz.CanCreateInProjectAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<ResourceType>(), ProjectId, Arg.Any<CancellationToken>())
            .Returns(true);
        _authz.BelongsToProjectOrganizationAsync(ProjectId, ResourceType.Server, Arg.Any<IEnumerable<int>?>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _authz.GetAccessibleResourceIdsAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Server, Permission.Write, Arg.Any<CancellationToken>())
            .Returns([ServerId]);
        _environments.FindProjectServerIdAsync(ProjectId, "build-host-01.example", Arg.Any<CancellationToken>()).Returns(ServerId);
        _environments.EnsureAsync(ProjectId, ServerId, Arg.Any<CancellationToken>())
            .Returns(new PipelineSetupEnvironmentResultDto { Name = "prod", Outcome = PipelineSetupEnvironmentOutcome.Created });
        _sut = new PipelineSetupEnvironmentController(_environments, _authz)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity("test")) } },
        };
    }

    [Fact]
    public async Task WithEveryRight_TheEnvironmentIsEnsuredForTheProjectsServer()
    {
        var result = await _sut.EnsureProductionEnvironment(Request, TestContext.Current.CancellationToken);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal("prod", Assert.IsType<PipelineSetupEnvironmentResultDto>(ok.Value).Name);
        await _environments.Received(1).EnsureAsync(ProjectId, ServerId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WithoutTheRightToCreateAnEnvironmentInTheProject_NothingIsCreated()
    {
        _authz.CanCreateInProjectAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Environment, ProjectId, Arg.Any<CancellationToken>())
            .Returns(false);

        var result = await _sut.EnsureProductionEnvironment(Request, TestContext.Current.CancellationToken);

        Assert.IsType<ForbidResult>(result.Result);
        await _environments.DidNotReceiveWithAnyArgs().EnsureAsync(default, default, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task WithoutWriteOnTheServer_NothingIsCreated()
    {
        _authz.GetAccessibleResourceIdsAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Server, Permission.Write, Arg.Any<CancellationToken>())
            .Returns([99]);

        var result = await _sut.EnsureProductionEnvironment(Request, TestContext.Current.CancellationToken);

        Assert.IsType<ForbidResult>(result.Result);
        await _environments.DidNotReceiveWithAnyArgs().EnsureAsync(default, default, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AServerTheProjectDoesNotHold_IsNotFound_AndNothingIsCreated()
    {
        var result = await _sut.EnsureProductionEnvironment(
            Request with { Server = "another-host" }, TestContext.Current.CancellationToken);

        Assert.IsType<NotFoundResult>(result.Result);
        await _environments.DidNotReceiveWithAnyArgs().EnsureAsync(default, default, TestContext.Current.CancellationToken);
    }
}
