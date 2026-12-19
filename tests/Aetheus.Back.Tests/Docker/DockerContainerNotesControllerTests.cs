// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using Aetheus.Back.Components.Docker;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;

namespace Aetheus.Back.Tests.Docker;

/// <summary>Recette R-80: reading the container comments takes Server.Read; writing one takes Server.Admin, like the
/// other Docker admin actions, and a blank comment answers 204 (deleted).</summary>
public sealed class DockerContainerNotesControllerTests
{
    private readonly IDockerContainerNoteService _service = Substitute.For<IDockerContainerNoteService>();
    private readonly IResourceAuthorizationService _authz = Substitute.For<IResourceAuthorizationService>();
    private readonly DockerContainerNotesController _sut;

    public DockerContainerNotesControllerTests()
    {
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<ResourceType>(), Arg.Any<int>(), Arg.Any<Permission>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _sut = new DockerContainerNotesController(_service, _authz)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin")], "test"))
                }
            }
        };
    }

    private void Deny(Permission permission) =>
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Server, 3, permission, Arg.Any<CancellationToken>())
            .Returns(false);

    [Fact]
    public void Controller_RequiresAuthentication()
    {
        Assert.NotNull(typeof(DockerContainerNotesController).GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true).SingleOrDefault());
    }

    [Fact]
    public async Task GetNotes_WithRead_ReturnsTheNotes()
    {
        var ct = TestContext.Current.CancellationToken;
        _service.GetNotesAsync(3, ct).Returns([new DockerContainerNoteDto { ContainerName = "atlas-prod-turn", Comment = "coturn" }]);

        var result = await _sut.GetNotes(3, ct);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal("coturn", Assert.Single(Assert.IsType<List<DockerContainerNoteDto>>(ok.Value)).Comment);
    }

    [Fact]
    public async Task GetNotes_WithoutRead_Forbids()
    {
        var ct = TestContext.Current.CancellationToken;
        Deny(Permission.Read);

        var result = await _sut.GetNotes(3, ct);

        Assert.IsType<ForbidResult>(result.Result);
        await _service.DidNotReceive().GetNotesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SaveNote_WithoutAdmin_ForbidsAndSavesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        Deny(Permission.Admin);

        var result = await _sut.SaveNote(3, new DockerContainerNoteSaveRequest { ContainerName = "atlas-prod-turn", Comment = "coturn" }, ct);

        Assert.IsType<ForbidResult>(result.Result);
        await _service.DidNotReceive().SaveNoteAsync(Arg.Any<int>(), Arg.Any<DockerContainerNoteSaveRequest>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SaveNote_WithAdmin_SavesUnderTheCallersName()
    {
        var ct = TestContext.Current.CancellationToken;
        var request = new DockerContainerNoteSaveRequest { ContainerName = "atlas-prod-turn", Comment = "coturn" };
        _service.SaveNoteAsync(3, request, "admin", ct).Returns(new DockerContainerNoteDto { ContainerName = "atlas-prod-turn", Comment = "coturn", UpdatedBy = "admin" });

        var result = await _sut.SaveNote(3, request, ct);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal("admin", Assert.IsType<DockerContainerNoteDto>(ok.Value).UpdatedBy);
    }

    [Fact]
    public async Task SaveNote_BlankComment_AnswersNoContent()
    {
        var ct = TestContext.Current.CancellationToken;
        var request = new DockerContainerNoteSaveRequest { ContainerName = "atlas-prod-turn", Comment = string.Empty };
        _service.SaveNoteAsync(3, request, "admin", ct).Returns((DockerContainerNoteDto?)null);

        var result = await _sut.SaveNote(3, request, ct);

        Assert.IsType<NoContentResult>(result.Result);
    }
}
