// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Organizations;
using Aetheus.Shared.Components.Organizations;
using Bunit;
using LyraEuropa.Blazor.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Organizations;

/// <summary>AET-1: the members page offers only the levels the server says this reader may change; a member whose level is
/// out of its reach is locked, with the reason. What the server refuses is proved in RoleResourceRightsDelegationIntegrationTests.</summary>
public sealed class OrganizationMemberLevelsTests : BunitContext
{
    private IRenderedComponent<OrganizationDetail> RenderMembers(params OrganizationRole[] changeable)
    {
        var handler = BunitTestHelper.RegisterServices(this, isAdmin: false, extraPermissionKeys: [PermissionKeys.OrganizationMembersManage]);
        // As the server sends it.
        handler.SetJsonResponse("api/organizations/1", new
        {
            Id = 1,
            Name = "Acme",
            Slug = "acme",
            Description = "",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Members = new[]
            {
                new OrganizationMemberDto(7, 70, "owner-olga", null, OrganizationRole.Owner, DateTime.UtcNow),
                new OrganizationMemberDto(8, 80, "maint-mia", null, OrganizationRole.Maintainer, DateTime.UtcNow),
                new OrganizationMemberDto(9, 90, "member-max", null, OrganizationRole.Member, DateTime.UtcNow)
            },
            Projects = Array.Empty<OrganizationProjectDto>(),
            ChangeableLevels = changeable
        });
        Services.GetRequiredService<Bunit.TestDoubles.BunitNavigationManager>().NavigateTo("/admin/organizations/1?tab=members");
        var cut = Render<OrganizationDetail>(parameters => parameters.Add(detail => detail.Id, 1));
        cut.WaitForAssertion(() => Assert.Contains("member-max", cut.Markup, StringComparison.Ordinal));
        return cut;
    }

    private static LyraDropDown<OrganizationRole> AddForm(IRenderedComponent<OrganizationDetail> cut) =>
        cut.FindComponents<LyraDropDown<OrganizationRole>>().Single(dropdown => dropdown.Instance.Id is not null).Instance;

    private static LyraDropDown<OrganizationRole> Row(IRenderedComponent<OrganizationDetail> cut, OrganizationRole level) =>
        cut.FindComponents<LyraDropDown<OrganizationRole>>().Single(dropdown => dropdown.Instance.Id is null && dropdown.Instance.Value == level).Instance;

    private static AngleSharp.Dom.IElement RemoveButton(IRenderedComponent<OrganizationDetail> cut, string username) =>
        cut.FindAll("tr").Single(row => row.TextContent.Contains(username, StringComparison.Ordinal)).QuerySelector("button.lyra-button--danger")
        ?? throw new InvalidOperationException($"No remove button on the row of {username}.");

    [Fact]
    public void AMembersManagerAlone_IsOfferedTheMemberLevelOnly_AndTheOtherMembersAreLockedWithTheReason()
    {
        var cut = RenderMembers(OrganizationRole.Member);

        Assert.Equal([OrganizationRole.Member], AddForm(cut).Options!.Select(option => option.Value));
        Assert.Contains("OrganizationLevelsWithinYourRights", cut.Markup, StringComparison.Ordinal);

        foreach (var (level, username, reason) in new[]
                 {
                     (OrganizationRole.Owner, "owner-olga", "OrganizationOwnerLevelNeedsFullAdministration"),
                     (OrganizationRole.Maintainer, "maint-mia", "OrganizationMemberLevelNotHeld")
                 })
        {
            Assert.True(Row(cut, level).Disabled, username);
            Assert.Equal([level], Row(cut, level).Options!.Select(option => option.Value));
            Assert.True(RemoveButton(cut, username).HasAttribute("disabled"), username);
            Assert.Equal(reason, RemoveButton(cut, username).GetAttribute("title"));
        }

        Assert.False(Row(cut, OrganizationRole.Member).Disabled);
        Assert.Equal([OrganizationRole.Member], Row(cut, OrganizationRole.Member).Options!.Select(option => option.Value));
        Assert.False(RemoveButton(cut, "member-max").HasAttribute("disabled"));
    }

    [Fact]
    public void AnOrganizationAdministrator_IsOfferedEveryLevel_AndNothingIsLocked()
    {
        var cut = RenderMembers(OrganizationRole.Member, OrganizationRole.Maintainer, OrganizationRole.Owner);

        Assert.All(cut.FindComponents<LyraDropDown<OrganizationRole>>(), dropdown =>
        {
            Assert.False(dropdown.Instance.Disabled);
            Assert.Equal(Enum.GetValues<OrganizationRole>(), dropdown.Instance.Options!.Select(option => option.Value));
        });
        Assert.DoesNotContain("OrganizationLevelsWithinYourRights", cut.Markup, StringComparison.Ordinal);
        Assert.All(new[] { "owner-olga", "maint-mia", "member-max" }, username => Assert.False(RemoveButton(cut, username).HasAttribute("disabled"), username));
    }
}
