// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using Aetheus.Front.Components.Organizations;
using Aetheus.Front.Components.Users;
using Aetheus.Front.Tests.TestDoubles;
using Aetheus.Shared.Components.Organizations;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Users;

/// <summary>
/// O-21 (owner order of 2026-12-11, "user, role and organization management does not work well"): each action of the
/// user and organization pages the server refuses (one's own account, the last administrator, the last Owner, the Owner
/// level, an organization still owning resources, a name already used) says the server's reason in the user's language
/// as a "save refused" warning, is not reported as a client error, and leaves the page as the server kept it. A membership
/// changed on a user's Organizations tab is not undone by a later save of its Roles tab.
/// </summary>
public sealed class IdentityAdministrationRefusalTests : BunitContext
{
    private const System.Reflection.BindingFlags PrivateInstance = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
    private readonly BunitTestHelper.TestHandler _handler;
    private readonly ImmediateDialogService _dialog;

    public IdentityAdministrationRefusalTests()
    {
        _handler = BunitTestHelper.RegisterServices(this, isAdmin: true);
        BunitTestHelper.UseImmediateDialogs(this);
        _dialog = (ImmediateDialogService)Services.GetRequiredService<LyraDialogService>();
        _handler.SetPaginatedJsonResponse("api/roles", new[] { new RoleDto { Id = 1, Name = RoleNames.Admin } });
        _handler.SetJsonResponse("api/users/1/effective-permissions", new UserPermissionSummaryDto());
        _handler.SetJsonResponse("api/users", new PaginatedResult<UserDto> { Items = [], TotalCount = 0 });
        _handler.SetJsonResponse("api/projects", new PaginatedResult<ProjectDto> { Items = [], TotalCount = 0 });
    }

    private static UserDto Account(params OrganizationRoleAssignmentDto[] held) => new()
    {
        Id = 1,
        Username = "alice",
        Email = "alice@example.org",
        IsActive = true,
        Roles = [],
        OrganizationRoles = [.. held]
    };

    private static OrganizationDetailDto Organization(params OrganizationMemberDto[] members) => new(
        Id: 1, Name: "Acme", Slug: "acme", Description: "", CreatedAt: DateTime.UtcNow, UpdatedAt: DateTime.UtcNow,
        Members: [.. members], Projects: [])
    { ChangeableLevels = Enum.GetValues<OrganizationRole>() };

    private static OrganizationMemberDto Member(int id, string name, OrganizationRole role) =>
        new(id, id * 10, name, $"{name}@example.org", role, DateTime.UtcNow);

    private void Refuse(HttpMethod method, string url, HttpStatusCode status, string message, string code) =>
        _handler.SetJsonResponse(method, url, new ApiError { Message = message, Code = code }, status);

    /// <summary>The refusal is said once, as a warning carrying the localized reason (the test localizer answers the
    /// resource key), nothing reads as an error, and no client error is reported.</summary>
    private void AssertRefusedWith(string resourceKey)
    {
        Assert.Contains(Services.Toasts(), toast =>
            toast.Severity == LyraSeverity.Warning && toast.Summary == "SaveRefused" && toast.Detail == resourceKey);
        Assert.DoesNotContain(Services.Toasts(), toast => toast.Severity == LyraSeverity.Danger);
        Assert.DoesNotContain(_handler.RequestsSnapshot(), request => request.Url.Contains("api/client-errors", StringComparison.Ordinal));
    }

    private string CurrentUri => Services.GetRequiredService<NavigationManager>().Uri;

    // ---------- the user page ----------

    [Fact]
    public async Task DeletingOnesOwnAccount_IsRefusedWithTheReason_AndTheAccountStaysOnScreen()
    {
        _handler.SetJsonResponse(HttpMethod.Get, "api/users/1", Account());
        Refuse(HttpMethod.Delete, "api/users/1", HttpStatusCode.BadRequest, "You cannot delete your own account.", UserErrorCodes.OwnAccount);
        _dialog.OpenResult = new UserPipelineHandover(null, false);
        var cut = Render<UserEdit>(parameters => parameters.Add(page => page.Id, 1));
        cut.WaitForAssertion(() => Assert.Contains("alice", cut.Markup, StringComparison.Ordinal));

        await cut.FindAll("button").First(button => button.TextContent.Contains("Delete", StringComparison.Ordinal)).ClickAsync(new());

        cut.WaitForAssertion(() => AssertRefusedWith("UserOwnAccount"));
        Assert.False(CurrentUri.EndsWith("/users", StringComparison.Ordinal), CurrentUri);
    }

    [Fact]
    public async Task DeletingAnAccount_GoesBackToTheList()
    {
        _handler.SetJsonResponse(HttpMethod.Get, "api/users/1", Account());
        _handler.SetResponse(HttpMethod.Delete, "api/users/1", HttpStatusCode.NoContent);
        _dialog.OpenResult = new UserPipelineHandover(null, false);
        var cut = Render<UserEdit>(parameters => parameters.Add(page => page.Id, 1));
        cut.WaitForAssertion(() => Assert.Contains("alice", cut.Markup, StringComparison.Ordinal));

        await cut.FindAll("button").First(button => button.TextContent.Contains("Delete", StringComparison.Ordinal)).ClickAsync(new());

        cut.WaitForAssertion(() => Assert.EndsWith("/users", CurrentUri, StringComparison.Ordinal));
        Assert.Contains(Services.Toasts(), toast => toast.Severity == LyraSeverity.Success);
    }

    /// <summary>Before O-21 the Roles tab kept the organization roles read when the page opened: a membership added on the
    /// Organizations tab, then a tick of Admin on the Roles tab, saved the old set and silently ended that membership.</summary>
    [Fact]
    public async Task AMembershipAddedOnTheOrganizationsTab_IsKeptByALaterRoleSave()
    {
        var reader = new OrganizationRoleAssignmentDto { OrganizationId = 10, OrganizationName = "Beta", Role = RoleNames.Reader };
        _handler.SetJsonResponse(HttpMethod.Get, "api/users/1", Account());
        _handler.SetJsonResponse("api/organizations?page=1&pageSize=200", new PaginatedResult<OrganizationDto>
        {
            Items = [new OrganizationDto(10, "Beta", "beta", "", 0, 0, default, default)],
            TotalCount = 1,
            Page = 1,
            PageSize = 200
        });
        _handler.SetJsonResponse(HttpMethod.Get, "api/users/1/organizations", new List<UserOrganizationDto>());
        _handler.SetOrganizations(new OrganizationDto(10, "Beta", "beta", "", 0, 0, default, default));
        _handler.SetJsonResponse(HttpMethod.Post, "api/organizations/10/members",
            new OrganizationMemberDto(77, 1, "alice", null, OrganizationRole.Member, default));
        _handler.SetJsonResponse(HttpMethod.Put, "api/users/1", Account(reader) with { Roles = [RoleNames.Admin] });
        var cut = Render<UserEdit>(parameters => parameters.Add(page => page.Id, 1));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role='tab']")));
        cut.FindAll("[role='tab']").First(tab => tab.TextContent.Trim() == "Organizations").Click();
        cut.WaitForAssertion(() => Assert.Contains("AddToOrganization", cut.Markup, StringComparison.Ordinal));

        // The server now holds the membership the add gives.
        _handler.SetJsonResponse(HttpMethod.Get, "api/users/1", Account(reader));
        var picker = cut.FindComponents<LyraDropDown<int?>>().Single(dropdown => dropdown.Instance.Id == "oe-formfield-pages-users-useredit-1");
        await cut.InvokeAsync(() => picker.Instance.ValueChanged.InvokeAsync(10));
        cut.WaitForAssertion(() => Assert.DoesNotContain(cut.FindAll("button"), button => button.TextContent.Contains("AddToOrganization", StringComparison.Ordinal) && button.HasAttribute("disabled")));
        await cut.FindAll("button").First(button => button.TextContent.Contains("AddToOrganization", StringComparison.Ordinal)).ClickAsync(new());
        cut.WaitForAssertion(() => Assert.Contains(_handler.RequestsSnapshot(), request => request.Method == "POST" && request.Url.EndsWith("api/organizations/10/members", StringComparison.Ordinal)));

        cut.FindAll("[role='tab']").First(tab => tab.TextContent.Trim() == "Roles").Click();
        cut.WaitForState(() => cut.FindAll(".role-assignment-picker").Count == 1);
        var roles = cut.FindComponent<RoleAssignmentPicker>();
        await cut.InvokeAsync(() => roles.Instance.SelectedRolesChanged.InvokeAsync([RoleNames.Admin]));

        cut.WaitForAssertion(() => Assert.Contains(_handler.RequestsSnapshot(), request => request.Method == "PUT" && request.Url.EndsWith("api/users/1", StringComparison.Ordinal)));
        var save = _handler.RequestDetails.Last(request => request.Method == "PUT" && request.Url.EndsWith("api/users/1", StringComparison.Ordinal));
        Assert.Contains("\"organizationId\":10", save.Body, StringComparison.Ordinal);
        Assert.Contains("\"role\":\"Reader\"", save.Body, StringComparison.Ordinal);
    }

    /// <summary>Opens account 1, then adds it to organization Beta (10) on the Organizations tab, the account read
    /// behind the add answering <paramref name="reReadStatus"/>.</summary>
    private async Task<IRenderedComponent<UserEdit>> AddToBetaAsync(HttpStatusCode reReadStatus)
    {
        _handler.SetJsonResponse(HttpMethod.Get, "api/users/1", Account());
        _handler.SetJsonResponse("api/organizations?page=1&pageSize=200", new PaginatedResult<OrganizationDto>
        {
            Items = [new OrganizationDto(10, "Beta", "beta", "", 0, 0, default, default)],
            TotalCount = 1,
            Page = 1,
            PageSize = 200
        });
        _handler.SetJsonResponse(HttpMethod.Get, "api/users/1/organizations", new List<UserOrganizationDto>());
        _handler.SetOrganizations(new OrganizationDto(10, "Beta", "beta", "", 0, 0, default, default));
        _handler.SetJsonResponse(HttpMethod.Post, "api/organizations/10/members",
            new OrganizationMemberDto(77, 1, "alice", null, OrganizationRole.Member, default));
        var cut = Render<UserEdit>(parameters => parameters.Add(page => page.Id, 1));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role='tab']")));
        cut.FindAll("[role='tab']").First(tab => tab.TextContent.Trim() == "Organizations").Click();
        cut.WaitForAssertion(() => Assert.Contains("AddToOrganization", cut.Markup, StringComparison.Ordinal));
        if (reReadStatus == HttpStatusCode.OK)
            _handler.SetJsonResponse(HttpMethod.Get, "api/users/1", Account(BetaReader));
        else
            _handler.SetResponse(HttpMethod.Get, "api/users/1", reReadStatus);
        var picker = cut.FindComponents<LyraDropDown<int?>>().Single(dropdown => dropdown.Instance.Id == "oe-formfield-pages-users-useredit-1");
        await cut.InvokeAsync(() => picker.Instance.ValueChanged.InvokeAsync(10));
        cut.WaitForAssertion(() => Assert.DoesNotContain(cut.FindAll("button"), button => button.TextContent.Contains("AddToOrganization", StringComparison.Ordinal) && button.HasAttribute("disabled")));
        await cut.FindAll("button").First(button => button.TextContent.Contains("AddToOrganization", StringComparison.Ordinal)).ClickAsync(new());
        cut.WaitForAssertion(() => Assert.Contains(_handler.RequestsSnapshot(), request => request.Method == "POST" && request.Url.EndsWith("api/organizations/10/members", StringComparison.Ordinal)));
        return cut;
    }

    private static readonly OrganizationRoleAssignmentDto BetaReader =
        new() { OrganizationId = 10, OrganizationName = "Beta", Role = RoleNames.Reader };

    private static async Task TickAdminOnTheRolesTabAsync(IRenderedComponent<UserEdit> cut)
    {
        cut.FindAll("[role='tab']").First(tab => tab.TextContent.Trim() == "Roles").Click();
        cut.WaitForState(() => cut.FindAll(".role-assignment-picker").Count == 1);
        var roles = cut.FindComponent<RoleAssignmentPicker>();
        await cut.InvokeAsync(() => roles.Instance.SelectedRolesChanged.InvokeAsync([RoleNames.Admin]));
    }

    private int RoleSaves(int accountId) => _handler.RequestsSnapshot().Count(request =>
        request.Method == "PUT" && request.Url.EndsWith($"api/users/{accountId}", StringComparison.Ordinal));

    /// <summary>O-21 review: a failed re-read after a membership change reached the page as an error, then the Roles tab
    /// refused every save, with "LoadFailed", until a page reload. Now the save reads the account again and says the
    /// memberships changed; the next click saves the fresh set.</summary>
    [Fact]
    public async Task AFailedReReadAfterAMembershipChange_IsReadAgainAtTheNextRoleSave_ThenTheRolesSave()
    {
        var cut = await AddToBetaAsync(HttpStatusCode.InternalServerError);
        Assert.DoesNotContain(Services.Toasts(), toast => toast.Severity == LyraSeverity.Danger);
        _handler.SetJsonResponse(HttpMethod.Get, "api/users/1", Account(BetaReader));
        _handler.SetJsonResponse(HttpMethod.Put, "api/users/1", Account(BetaReader) with { Roles = [RoleNames.Admin] });

        await TickAdminOnTheRolesTabAsync(cut);
        cut.WaitForAssertion(() => AssertRefusedWith("AccountRolesReloaded"));
        Assert.Equal(0, RoleSaves(1));

        await TickAdminOnTheRolesTabAsync(cut);
        cut.WaitForAssertion(() => Assert.Equal(1, RoleSaves(1)));
        var save = _handler.RequestDetails.Last(request => request.Method == "PUT" && request.Url.EndsWith("api/users/1", StringComparison.Ordinal));
        Assert.Contains("\"organizationId\":10", save.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AReReadThatStillFails_SaysToReload_AndSavesNothing()
    {
        var cut = await AddToBetaAsync(HttpStatusCode.InternalServerError);

        await TickAdminOnTheRolesTabAsync(cut);

        cut.WaitForAssertion(() => AssertRefusedWith("AccountRolesStale"));
        Assert.Equal(0, RoleSaves(1));
    }

    /// <summary>O-21 review: the stale mark belonged to the page, not the account; another account opened by navigation
    /// could not save its roles either.</summary>
    [Fact]
    public async Task AnotherAccountOpenedAfterAFailedReRead_SavesItsRoles()
    {
        var cut = await AddToBetaAsync(HttpStatusCode.InternalServerError);
        _handler.SetJsonResponse(HttpMethod.Get, "api/users/2", Account() with { Id = 2, Username = "bob", Email = "bob@example.org" });
        _handler.SetJsonResponse("api/users/2/effective-permissions", new UserPermissionSummaryDto());
        _handler.SetJsonResponse(HttpMethod.Get, "api/users/2/organizations", new List<UserOrganizationDto>());
        _handler.SetJsonResponse(HttpMethod.Put, "api/users/2", Account() with { Id = 2, Username = "bob", Roles = [RoleNames.Admin] });

        cut.Render(parameters => parameters.Add(page => page.Id, 2));
        cut.WaitForAssertion(() => Assert.Contains("bob", cut.Markup, StringComparison.Ordinal));
        await TickAdminOnTheRolesTabAsync(cut);

        cut.WaitForAssertion(() => Assert.Equal(1, RoleSaves(2)));
    }

    // ---------- the organization page ----------

    private IRenderedComponent<OrganizationDetail> RenderMembers(params OrganizationMemberDto[] members)
    {
        _handler.SetJsonResponse(HttpMethod.Get, "api/organizations/1", Organization(members));
        Services.GetRequiredService<Bunit.TestDoubles.BunitNavigationManager>().NavigateTo("/admin/organizations/1?tab=members");
        var cut = Render<OrganizationDetail>(parameters => parameters.Add(detail => detail.Id, 1));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button[title='Remove']")));
        return cut;
    }

    [Fact]
    public async Task AnOwnerLevelChangeTheServerRefuses_SaysWhy_AndTheRowKeepsItsLevel()
    {
        var cut = RenderMembers(Member(7, "alice", OrganizationRole.Owner), Member(8, "bob", OrganizationRole.Member));
        Refuse(HttpMethod.Put, "api/organizations/1/members/8", HttpStatusCode.Forbidden,
            "Only an organization's full administrator gives or takes the Owner level (Organization Admin).",
            OrganizationErrorCodes.OwnerLevelNeedsFullAdministration);
        var bob = cut.FindComponents<LyraDropDown<OrganizationRole>>()
            .Single(dropdown => dropdown.Instance.Value == OrganizationRole.Member && dropdown.Instance.Id is null);

        await cut.InvokeAsync(() => bob.Instance.ValueChanged.InvokeAsync(OrganizationRole.Owner));

        cut.WaitForAssertion(() => AssertRefusedWith("OrganizationOwnerLevelNeedsFullAdministration"));
        Assert.Equal(OrganizationRole.Member, bob.Instance.Value);
        Assert.Equal(1, cut.FindComponents<LyraDropDown<OrganizationRole>>().Count(dropdown => dropdown.Instance.Value == OrganizationRole.Owner));
    }

    [Fact]
    public async Task DemotingTheLastOwner_IsARefusal_NotAClientError()
    {
        var cut = RenderMembers(Member(7, "alice", OrganizationRole.Owner));
        var alice = cut.FindComponents<LyraDropDown<OrganizationRole>>().Single(dropdown => dropdown.Instance.Value == OrganizationRole.Owner);

        await cut.InvokeAsync(() => alice.Instance.ValueChanged.InvokeAsync(OrganizationRole.Member));

        cut.WaitForAssertion(() => AssertRefusedWith("OrganizationLastOwner"));
        Assert.DoesNotContain(_handler.RequestsSnapshot(), request => request.Method == "PUT");
    }

    [Fact]
    public async Task AddingAMemberTheServerRefuses_SaysWhy()
    {
        var cut = RenderMembers(Member(7, "alice", OrganizationRole.Owner));
        Refuse(HttpMethod.Post, "api/organizations/1/members", HttpStatusCode.Conflict, "User 'bob' is already a member of 'Acme'.", "");
        var picker = cut.FindComponent<LyraAutocomplete<int?>>();
        await cut.InvokeAsync(() => picker.Instance.ValueChanged.InvokeAsync(80));

        await cut.FindAll("button").First(button => button.GetAttribute("title") == "AddMember").ClickAsync(new());

        cut.WaitForAssertion(() => AssertRefusedWith("User 'bob' is already a member of 'Acme'."));
    }

    [Fact]
    public async Task DeletingAnOrganizationThatStillOwnsResources_SaysWhy_AndStaysOnThePage()
    {
        _dialog.ConfirmResult = true;
        _handler.SetJsonResponse(HttpMethod.Get, "api/organizations/1", Organization(Member(7, "alice", OrganizationRole.Owner)));
        Refuse(HttpMethod.Delete, "api/organizations/1", HttpStatusCode.Conflict,
            "This organization still owns projects, servers or other resources: move or delete them first.",
            OrganizationErrorCodes.StillOwnsResources);
        Services.GetRequiredService<Bunit.TestDoubles.BunitNavigationManager>().NavigateTo("/admin/organizations/1");
        var cut = Render<OrganizationDetail>(parameters => parameters.Add(detail => detail.Id, 1));
        cut.WaitForAssertion(() => Assert.Contains(cut.FindAll("button"), button => button.TextContent.Trim() == "Delete"));

        await cut.FindAll("button").First(button => button.TextContent.Trim() == "Delete").ClickAsync(new());

        cut.WaitForAssertion(() => AssertRefusedWith("OrganizationStillOwnsResources"));
        Assert.EndsWith("/admin/organizations/1", CurrentUri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreatingAnOrganizationWithANameAlreadyUsed_KeepsTheDialogOpenWithTheReason()
    {
        Refuse(HttpMethod.Post, "api/organizations", HttpStatusCode.Conflict, "Organization name 'Acme' already exists.", "");
        var cut = Render<OrganizationDialog>();
        var form = (OrganizationFormModel)typeof(OrganizationDialog).GetField("_model", PrivateInstance)!.GetValue(cut.Instance)!;
        form.Name = "Acme";

        await cut.InvokeAsync(() => (Task)typeof(OrganizationDialog).GetMethod("OnSubmit", PrivateInstance)!.Invoke(cut.Instance, [])!);

        Assert.Equal("Organization name 'Acme' already exists.", typeof(OrganizationDialog).GetField("_error", PrivateInstance)!.GetValue(cut.Instance));
        cut.Render();
        Assert.Contains("already exists.", cut.Find(".lyra-alert").TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain(Services.Toasts(), toast => toast.Severity == LyraSeverity.Danger);
        Assert.DoesNotContain(_handler.RequestsSnapshot(), request => request.Url.Contains("api/client-errors", StringComparison.Ordinal));
    }
}
