// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using Aetheus.Back.Components.Organizations;
using Aetheus.Shared.Components.Organizations;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using NSubstitute;

namespace Aetheus.Back.Tests;

public class OrganizationsControllerTests
{
    private readonly IOrganizationService _serviceMock = Substitute.For<IOrganizationService>();
    private readonly Aetheus.Back.Services.IResourceAuthorizationService _authz =
        Substitute.For<Aetheus.Back.Services.IResourceAuthorizationService>();
    private readonly Aetheus.Back.Services.IRoleGrantAuthority _grants =
        Substitute.For<Aetheus.Back.Services.IRoleGrantAuthority>();
    private readonly OrganizationsController _sut;

    public OrganizationsControllerTests()
    {
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), PermissionKeys.OrganizationMembersManage, Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(true);
        MayChange(OrganizationRole.Member, OrganizationRole.Maintainer, OrganizationRole.Owner);
        _sut = new OrganizationsController(_serviceMock, _authz, _grants);
        _sut.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.Name, "admin"), new Claim(ClaimTypes.Role, "Admin")], "test"))
            }
        };
    }

    private void MayChange(params OrganizationRole[] levels) =>
        _grants.GetChangeableLevelsAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(levels);

    private void ActAsOrganizationAdmin() =>
        _sut.ControllerContext.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "org-admin")], "test"));

    // S2: an Organization Admin cannot walk the global user ids.
    [Fact]
    public async Task AddMember_OrganizationAdminById_IsRefused()
    {
        ActAsOrganizationAdmin();

        var result = await _sut.AddMember(1,
            new AddOrganizationMemberRequest { UserId = 5, Role = OrganizationRole.Member }, TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result.Result);
        await _serviceMock.DidNotReceive().AddMemberAsync(
            Arg.Any<int>(), Arg.Any<AddOrganizationMemberRequest>(), Arg.Any<CancellationToken>());
    }

    // S2: by exact login it works, and the found user's e-mail is not read back.
    [Fact]
    public async Task AddMember_OrganizationAdminByLogin_HidesTheEmail()
    {
        ActAsOrganizationAdmin();
        _serviceMock.AddMemberAsync(1, Arg.Any<AddOrganizationMemberRequest>(), Arg.Any<CancellationToken>())
            .Returns(new OrganizationMemberDto(10, 5, "bob", "b@c.d", OrganizationRole.Member, DateTime.UtcNow));

        var result = await _sut.AddMember(1,
            new AddOrganizationMemberRequest { UserLogin = "bob", Role = OrganizationRole.Member }, TestContext.Current.CancellationToken);

        var member = Assert.IsType<OrganizationMemberDto>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Null(member.Email);
    }

    [Fact]
    public async Task GetOrganizations_ReturnsOk()
    {
        // The site Admin administers every organization (null): the list is not limited.
        _authz.GetOrganizationsWithPermissionKeyAsync(Arg.Any<ClaimsPrincipal>(), PermissionKeys.OrganizationMembersManage, Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<int>?)null);
        _serviceMock.GetOrganizationsAsync(null, Arg.Any<PaginationRequest>(), null, Arg.Any<CancellationToken>())
            .Returns(new PaginatedResult<OrganizationDto>
            {
                Items = [new OrganizationDto(1, "Acme", "acme", "", 2, 3, DateTime.UtcNow, DateTime.UtcNow)],
                TotalCount = 1
            });

        var result = await _sut.GetOrganizations(null, new PaginationRequest(), null, TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result.Result);
    }

    [Fact]
    public async Task GetMyOrganizations_ReturnsOk()
    {
        _serviceMock.GetMyOrganizationsAsync("admin", Arg.Any<CancellationToken>())
            .Returns([new MyOrganizationDto(1, "Acme", "acme", OrganizationRole.Owner)]);

        var result = await _sut.GetMyOrganizations(TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result.Result);
    }

    [Fact]
    public async Task GetMyOrganizations_NoUsername_ReturnsUnauthorized()
    {
        _sut.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity()) }
        };

        var result = await _sut.GetMyOrganizations(TestContext.Current.CancellationToken);

        Assert.IsType<UnauthorizedResult>(result.Result);
    }

    [Fact]
    public async Task GetOrganization_Found_ReturnsOk()
    {
        _serviceMock.GetOrganizationAsync(1, Arg.Any<CancellationToken>())
            .Returns(new OrganizationDetailDto(1, "Acme", "acme", "", DateTime.UtcNow, DateTime.UtcNow, [], []));

        var result = await _sut.GetOrganization(1, TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result.Result);
    }

    [Fact]
    public async Task GetOrganization_NotFound_ReturnsNotFound()
    {
        _serviceMock.GetOrganizationAsync(99, Arg.Any<CancellationToken>())
            .Returns((OrganizationDetailDto?)null);

        var result = await _sut.GetOrganization(99, TestContext.Current.CancellationToken);

        Assert.IsType<NotFoundResult>(result.Result);
    }

    [Fact]
    public async Task CreateOrganization_ReturnsCreated()
    {
        _serviceMock.CreateOrganizationAsync(Arg.Any<CreateOrganizationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new OrganizationDto(1, "New", "new", "", 0, 0, DateTime.UtcNow, DateTime.UtcNow));

        var result = await _sut.CreateOrganization(
            new CreateOrganizationRequest { Name = "New", Slug = "new" }, TestContext.Current.CancellationToken);

        Assert.IsType<CreatedAtActionResult>(result.Result);
    }

    [Fact]
    public async Task UpdateOrganization_Found_ReturnsOk()
    {
        _serviceMock.UpdateOrganizationAsync(1, Arg.Any<UpdateOrganizationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new OrganizationDto(1, "Up", "up", "", 0, 0, DateTime.UtcNow, DateTime.UtcNow));

        var result = await _sut.UpdateOrganization(1,
            new UpdateOrganizationRequest { Name = "Up", Slug = "up" }, TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result.Result);
    }

    [Fact]
    public async Task UpdateOrganization_NotFound_ReturnsNotFound()
    {
        _serviceMock.UpdateOrganizationAsync(99, Arg.Any<UpdateOrganizationRequest>(), Arg.Any<CancellationToken>())
            .Returns((OrganizationDto?)null);

        var result = await _sut.UpdateOrganization(99,
            new UpdateOrganizationRequest { Name = "X", Slug = "x" }, TestContext.Current.CancellationToken);

        Assert.IsType<NotFoundResult>(result.Result);
    }

    [Fact]
    public async Task DeleteOrganization_Found_ReturnsNoContent()
    {
        _serviceMock.DeleteOrganizationAsync(1, Arg.Any<CancellationToken>()).Returns(true);

        var result = await _sut.DeleteOrganization(1, TestContext.Current.CancellationToken);

        Assert.IsType<NoContentResult>(result);
    }

    [Fact]
    public async Task DeleteOrganization_NotFound_ReturnsNotFound()
    {
        _serviceMock.DeleteOrganizationAsync(99, Arg.Any<CancellationToken>()).Returns(false);

        var result = await _sut.DeleteOrganization(99, TestContext.Current.CancellationToken);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task AddMember_ReturnsOk()
    {
        _serviceMock.AddMemberAsync(1, Arg.Any<AddOrganizationMemberRequest>(), Arg.Any<CancellationToken>())
            .Returns(new OrganizationMemberDto(10, 5, "bob", "b@c.d", OrganizationRole.Member, DateTime.UtcNow));

        var result = await _sut.AddMember(1,
            new AddOrganizationMemberRequest { UserId = 5, Role = OrganizationRole.Member }, TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result.Result);
    }

    // R-10: only a site-wide Admin or a holder of org.members.manage for the organization (R-11) manages its members.
    [Fact]
    public async Task AddMember_NotOrganizationAdmin_IsForbidden()
    {
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), PermissionKeys.OrganizationMembersManage, 1, Arg.Any<CancellationToken>()).Returns(false);

        var result = await _sut.AddMember(1,
            new AddOrganizationMemberRequest { UserId = 5, Role = OrganizationRole.Member }, TestContext.Current.CancellationToken);

        Assert.IsType<ForbidResult>(result.Result);
        await _serviceMock.DidNotReceive().AddMemberAsync(
            Arg.Any<int>(), Arg.Any<AddOrganizationMemberRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateMember_Found_ReturnsOk()
    {
        _serviceMock.UpdateMemberAsync(1, 10, Arg.Any<UpdateOrganizationMemberRequest>(), Arg.Any<MemberChangeAuthority>(), Arg.Any<CancellationToken>())
            .Returns(new OrganizationMemberDto(10, 5, "bob", null, OrganizationRole.Owner, DateTime.UtcNow));

        var result = await _sut.UpdateMember(1, 10,
            new UpdateOrganizationMemberRequest { Role = OrganizationRole.Owner }, TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result.Result);
    }

    [Fact]
    public async Task UpdateMember_NotFound_ReturnsNotFound()
    {
        _serviceMock.UpdateMemberAsync(1, 99, Arg.Any<UpdateOrganizationMemberRequest>(), Arg.Any<MemberChangeAuthority>(), Arg.Any<CancellationToken>())
            .Returns((OrganizationMemberDto?)null);

        var result = await _sut.UpdateMember(1, 99,
            new UpdateOrganizationMemberRequest { Role = OrganizationRole.Owner }, TestContext.Current.CancellationToken);

        Assert.IsType<NotFoundResult>(result.Result);
    }

    [Fact]
    public async Task RemoveMember_Found_ReturnsNoContent()
    {
        _serviceMock.RemoveMemberAsync(1, 10, Arg.Any<MemberChangeAuthority>(), Arg.Any<CancellationToken>()).Returns(true);

        var result = await _sut.RemoveMember(1, 10, TestContext.Current.CancellationToken);

        Assert.IsType<NoContentResult>(result);
    }

    [Fact]
    public async Task RemoveMember_NotFound_ReturnsNotFound()
    {
        _serviceMock.RemoveMemberAsync(1, 99, Arg.Any<MemberChangeAuthority>(), Arg.Any<CancellationToken>()).Returns(false);

        var result = await _sut.RemoveMember(1, 99, TestContext.Current.CancellationToken);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task AssignProjects_ReturnsNoContent()
    {
        _serviceMock.AssignProjectsAsync(1, Arg.Any<List<int>>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var result = await _sut.AssignProjects(1, new AssignProjectsRequest { ProjectIds = [10, 20] }, TestContext.Current.CancellationToken);

        Assert.IsType<NoContentResult>(result);
    }

    // O-21, AET-1: a holder of org.members.manage alone neither gives nor takes a level carrying rights it lacks: it would
    // otherwise promote itself or a second account, or demote the organization's administrator. The level read and the
    // decision happen in the service, on the member it writes (under the owners lock): the controller hands it what the
    // caller may do.
    [Theory]
    [InlineData(OrganizationRole.Owner, OrganizationErrorCodes.OwnerLevelNeedsFullAdministration)]
    [InlineData(OrganizationRole.Maintainer, OrganizationErrorCodes.RoleRightsNotHeld)]
    public async Task MembersManagerAlone_NeitherGivesNorTakesALevelItDoesNotHold(OrganizationRole level, string code)
    {
        ActAsOrganizationAdmin();
        MayChange(OrganizationRole.Member);
        var ct = TestContext.Current.CancellationToken;
        MemberChangeAuthority? authority = null;
        _serviceMock.UpdateMemberAsync(1, 10, Arg.Any<UpdateOrganizationMemberRequest>(),
                Arg.Do<MemberChangeAuthority>(given => authority = given), Arg.Any<CancellationToken>())
            .Returns(new OrganizationMemberDto(10, 5, "bob", null, OrganizationRole.Member, DateTime.UtcNow));

        var refused = Assert.IsType<ObjectResult>((await _sut.AddMember(1,
            new AddOrganizationMemberRequest { UserLogin = "bob", Role = level }, ct)).Result);
        Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);
        Assert.Equal(code, Assert.IsType<ApiError>(refused.Value).Code);
        await _serviceMock.DidNotReceive().AddMemberAsync(Arg.Any<int>(), Arg.Any<AddOrganizationMemberRequest>(), Arg.Any<CancellationToken>());

        await _sut.UpdateMember(1, 10, new UpdateOrganizationMemberRequest { Role = level }, ct);
        Assert.False(await Assert.IsType<MemberChangeAuthority>(authority).MayTakeLevelAsync(level, ct));
        Assert.False(await authority.MayGiveLevelToAsync(5, level, ct));
        Assert.True(await authority.MayTakeLevelAsync(OrganizationRole.Member, ct));
        Assert.True(await authority.MayGiveLevelToAsync(5, OrganizationRole.Member, ct));
    }

    [Fact]
    public async Task TheCaller_GivesItselfOnlyALevelWhoseRightsItHolds_AndARemovalAsksTheRolesOfTheMember()
    {
        _sut.ControllerContext.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "5")], "test"));
        var ct = TestContext.Current.CancellationToken;
        MemberChangeAuthority? authority = null;
        _serviceMock.RemoveMemberAsync(1, 10, Arg.Do<MemberChangeAuthority>(given => authority = given), Arg.Any<CancellationToken>()).Returns(true);
        _grants.HoldsMembershipLevelAsync(Arg.Any<ClaimsPrincipal>(), 1, Arg.Any<OrganizationRole>(), Arg.Any<CancellationToken>()).Returns(false);
        _grants.HoldsRolesOfAsync(Arg.Any<ClaimsPrincipal>(), 1, 6, Arg.Any<CancellationToken>()).Returns(false);

        Assert.IsType<NoContentResult>(await _sut.RemoveMember(1, 10, ct));

        Assert.False(await Assert.IsType<MemberChangeAuthority>(authority).MayGiveLevelToAsync(5, OrganizationRole.Member, ct));
        Assert.True(await authority.MayGiveLevelToAsync(6, OrganizationRole.Member, ct));
        Assert.False(await authority.MayTakeRolesOfAsync(6, ct));
        await _grants.Received(1).HoldsRolesOfAsync(Arg.Any<ClaimsPrincipal>(), 1, 6, Arg.Any<CancellationToken>());
    }
}
