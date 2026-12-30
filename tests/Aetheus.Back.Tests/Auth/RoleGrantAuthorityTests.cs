// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Aetheus.Shared.Components.Auth;
using NSubstitute;

namespace Aetheus.Back.Tests.Auth;

/// <summary>AET-1 (owner decision 2026-12-24): a membership level is compared by what its role gives now, never by its
/// name. The roles are the built-in ones with the rights each test gives them; the caller holds one role of the
/// organization. The default roles over HTTP are in RoleResourceRightsDelegationIntegrationTests.</summary>
public class RoleGrantAuthorityTests
{
    private const int Organization = 1;
    private const int CallerId = 5;
    private static readonly RoleInOrganization Reader = new(1, RoleNames.Reader, null);
    private static readonly RoleInOrganization Contributor = new(2, RoleNames.Contributor, null);
    private static readonly RoleInOrganization Administrator = new(3, RoleNames.OrganizationAdmin, null);
    private static readonly RoleInOrganization CallersRole = new(9, "Members managers", Organization);

    private static readonly RoleRights Read = RoleRights.OfKeys([PermissionKeys.ServerView]);
    private static readonly RoleRights Write = RoleRights.OfKeys([PermissionKeys.ServerEdit]);
    private static readonly RoleRights MembersManage = RoleRights.OfKeys([PermissionKeys.OrganizationMembersManage]);

    private static ClaimsPrincipal Caller(params string[] siteRoles) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, "5"), .. siteRoles.Select(role => new Claim(ClaimTypes.Role, role))], "test"));

    private static RoleGrantAuthority Authority(RoleRights reader, RoleRights contributor, RoleRights administrator, RoleRights caller)
    {
        var repository = Substitute.For<IOrganizationRoleAssignmentRepository>();
        var roles = new[] { Reader, Contributor, Administrator, CallersRole };
        var rights = new Dictionary<int, RoleRights> { [1] = reader, [2] = contributor, [3] = administrator, [9] = caller };
        repository.ResolveRolesAsync(Arg.Any<IEnumerable<(int OrganizationId, string Name)>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IEnumerable<(int OrganizationId, string Name)>>().ToDictionary(pair => pair, pair => roles.Single(role => role.Name == pair.Name)));
        repository.GetRightsByRoleAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<int>>().ToDictionary(id => id, id => rights[id]));
        repository.GetRightsOfRolesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => RoleRights.Union(call.Arg<IReadOnlyCollection<int>>().Select(id => rights[id])));
        repository.GetForUserInOrganizationAsync(CallerId, Organization, Arg.Any<CancellationToken>())
            .Returns([new UserOrganizationRole { UserId = CallerId, OrganizationId = Organization, RoleId = 9, Role = new Role { Id = 9, Name = CallersRole.Name, OrganizationId = Organization } }]);
        repository.GetRolesOfOrganizationAsync(Organization, Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns([.. roles]);
        return new RoleGrantAuthority(repository);
    }

    private static Task<bool> MayCreateAsync(RoleGrantAuthority authority, string role) => authority.HoldsRequestedAsync(
        Caller(), [new OrganizationRoleAssignmentDto { OrganizationId = Organization, Role = role }], TestContext.Current.CancellationToken);

    [Fact]
    public async Task DefaultLevels_OnlyBelongingIsOpenToAMembersManager()
    {
        var authority = Authority(Read, Write, Write, MembersManage);

        Assert.Equal([OrganizationRole.Member], await authority.GetChangeableLevelsAsync(Caller(), Organization, TestContext.Current.CancellationToken));
        Assert.True(await MayCreateAsync(authority, RoleNames.Reader));
        Assert.False(await MayCreateAsync(authority, RoleNames.Contributor));
        Assert.Equal([Reader.Id, CallersRole.Id], await authority.GetGivableRoleIdsAsync(Caller(), Organization, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AReaderRoleWidenedByASiteAdmin_IsNoLongerOpen()
    {
        var authority = Authority(Write, Write, Write, MembersManage);

        Assert.Empty(await authority.GetChangeableLevelsAsync(Caller(), Organization, TestContext.Current.CancellationToken));
        Assert.False(await MayCreateAsync(authority, RoleNames.Reader));
    }

    [Fact]
    public async Task AContributorRoleNarrowedToReading_IsOpen()
    {
        var authority = Authority(Read, Read, Write, MembersManage);

        Assert.Equal([OrganizationRole.Member, OrganizationRole.Maintainer],
            await authority.GetChangeableLevelsAsync(Caller(), Organization, TestContext.Current.CancellationToken));
        Assert.True(await MayCreateAsync(authority, RoleNames.Contributor));
    }

    /// <summary>The Owner level keeps needing every administration key, even when a site Admin took one from its role.</summary>
    [Fact]
    public async Task TheOwnerLevel_NeedsItsRightsAndEveryAdministrationKey()
    {
        var ct = TestContext.Current.CancellationToken;
        var keys = RoleRights.OfKeys(PermissionCatalog.OrganizationAdministrationKeys);

        Assert.False(await Authority(Read, Write, MembersManage, MembersManage).HoldsMembershipLevelAsync(Caller(), Organization, OrganizationRole.Owner, ct));
        Assert.False(await Authority(Read, Write, Write, keys).HoldsMembershipLevelAsync(Caller(), Organization, OrganizationRole.Owner, ct));
        Assert.True(await Authority(Read, Write, Write, RoleRights.Union([keys, Write])).HoldsMembershipLevelAsync(Caller(), Organization, OrganizationRole.Owner, ct));
    }

    /// <summary>For itself, belonging is no exception: a caller raises its own rights by no level.</summary>
    [Fact]
    public async Task ItsOwnLevel_NeedsTheRightsOfTheLevel()
    {
        var authority = Authority(Read, Write, Write, MembersManage);

        Assert.False(await authority.HoldsMembershipLevelAsync(Caller(), Organization, OrganizationRole.Member, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheSiteAdmin_ChangesEveryLevelAndGivesEveryRole()
    {
        var ct = TestContext.Current.CancellationToken;
        var authority = Authority(Read, Write, Write, RoleRights.None);

        Assert.Equal(Enum.GetValues<OrganizationRole>(), await authority.GetChangeableLevelsAsync(Caller(RoleNames.Admin), Organization, ct));
        Assert.Equal([1, 2, 3, 9], await authority.GetGivableRoleIdsAsync(Caller(RoleNames.Admin), Organization, ct));
    }
}
