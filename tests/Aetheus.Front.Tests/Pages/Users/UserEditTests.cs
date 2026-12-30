// SPDX-License-Identifier: EUPL-1.2
using System.Reflection;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using LyraEuropa.Blazor.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages;

public class UserEditTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public UserEditTests()
    {
        _handler = BunitTestHelper.RegisterServices(this, isAdmin: true);
        _handler.SetOrganizations();
    }

    private void SetupRoles(params string[] roles) =>
        _handler.SetPaginatedJsonResponse("api/roles",
            roles.Select((role, index) => new RoleDto
            {
                Id = index + 1,
                Name = role,
                Description = $"{role} description"
            }));

    private void SetupMocks(int id = 1)
    {
        SetupRoles("Admin", "Viewer", "Editor");
        _handler.SetJsonResponse($"api/users/{id}", new UserDto
        {
            Id = id,
            Username = "testuser",
            Email = "test@example.com",
            IsActive = true,
            Roles = ["Viewer"]
        });
        _handler.SetJsonResponse($"api/users/{id}/effective-permissions", new UserPermissionSummaryDto
        {
            EffectivePermissions =
            [
                new EffectivePermissionDto { ResourceType = ResourceType.Server, Permission = Permission.Read }
            ]
        });
        _handler.SetJsonResponse("api/users", new UserDto { Id = id, Username = "testuser" });
    }

    [Fact]
    public void EditUser_LoadsExistingData()
    {
        SetupMocks();
        var cut = Render<UserEdit>(p => p.Add(x => x.Id, 1));
        cut.WaitForState(() => !cut.Markup.Contains("rz-progressbar-circular"));

        // The existing user is fetched and its username is mapped into the form model.
        Assert.Contains(_handler.Requests, r => r.Method == "GET" && r.Url.Contains("api/users/1"));
        var model = typeof(UserEdit).GetField("_model", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cut.Instance)!;
        Assert.Equal("testuser", (string)model.GetType().GetProperty("Username")!.GetValue(model)!);
    }

    [Fact]
    public void NonAdmin_RedirectsToHome()
    {
        var handler = BunitTestHelper.RegisterServices(this, isAdmin: false);
        Render<UserEdit>(p => p.Add(x => x.Id, 1));

        // The non-admin guard returns before any roles/user data is fetched.
        Assert.DoesNotContain(handler.Requests, r => r.Url.Contains("api/roles"));
    }

    [Fact]
    public void EditUser_WithMultipleRoles_LoadsCorrectly()
    {
        SetupRoles("Admin", "Viewer", "Editor");
        _handler.SetJsonResponse("api/users/2", new UserDto
        {
            Id = 2,
            Username = "admin-user",
            Email = "admin@example.com",
            IsActive = true,
            Roles = ["Admin", "Editor"]
        });
        _handler.SetJsonResponse("api/users/2/permissions", new UserPermissionSummaryDto
        {
            EffectivePermissions = []
        });

        var cut = Render<UserEdit>(p => p.Add(x => x.Id, 2));
        cut.WaitForState(() => !cut.Markup.Contains("rz-progressbar-circular"));

        // Both assigned roles are loaded into the form model.
        var model = typeof(UserEdit).GetField("_model", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cut.Instance)!;
        var roles = (List<string>)model.GetType().GetProperty("Roles")!.GetValue(model)!;
        Assert.Contains("Admin", roles);
        Assert.Contains("Editor", roles);
    }

    [Fact]
    public void EditUser_InactiveUser_LoadsCorrectly()
    {
        SetupRoles("Viewer");
        _handler.SetJsonResponse("api/users/3", new UserDto
        {
            Id = 3,
            Username = "inactive-user",
            Email = null,
            IsActive = false,
            Roles = []
        });
        _handler.SetJsonResponse("api/users/3/permissions", new UserPermissionSummaryDto
        {
            EffectivePermissions = []
        });

        var cut = Render<UserEdit>(p => p.Add(x => x.Id, 3));
        cut.WaitForState(() => !cut.Markup.Contains("rz-progressbar-circular"));

        // The inactive flag is carried into the form model.
        var model = typeof(UserEdit).GetField("_model", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cut.Instance)!;
        Assert.False((bool)model.GetType().GetProperty("IsActive")!.GetValue(model)!);
    }

    [Fact]
    public async Task ExistingUser_RoleClick_SavesImmediatelyWithoutSaveButton()
    {
        SetupMocks();
        _handler.SetJsonResponse(HttpMethod.Put, "api/users/1", new UserDto
        {
            Id = 1,
            Username = "testuser",
            Email = "test@example.com",
            IsActive = true,
            Roles = ["Viewer", "Admin"]
        });
        Services.GetRequiredService<NavigationManager>()
            .NavigateTo("http://localhost/users/1?tab=roles");
        var cut = Render<UserEdit>(parameters => parameters.Add(component => component.Id, 1));
        cut.WaitForState(() => cut.FindAll(".role-assignment-picker").Count == 1);

        var roleCard = cut.Find(".iam-role-assignment-card");
        Assert.DoesNotContain(roleCard.QuerySelectorAll("button"), button =>
            string.Equals(button.TextContent.Trim(), "Save", StringComparison.OrdinalIgnoreCase));

        var picker = cut.FindComponent<RoleAssignmentPicker>();
        await cut.InvokeAsync(() =>
            picker.Instance.SelectedRolesChanged.InvokeAsync(["Viewer", "Admin"]));

        var request = Assert.Single(_handler.RequestDetails, request =>
            request.Method == "PUT" && request.Url.Contains("api/users/1"));
        Assert.Contains("\"Admin\"", request.Body);
        // R-41: no "Saving" or "Saved" text in the card; the success toast confirms, the veil class is gone once saved.
        cut.WaitForAssertion(() => Assert.Contains(Services.Toasts(),
            message => message.Severity == LyraSeverity.Success && message.Detail == "UserSaved"));
        Assert.DoesNotContain("Saving", roleCard.TextContent);
        Assert.DoesNotContain("Saved", roleCard.TextContent);
        Assert.DoesNotContain("iam-autosave-busy", cut.Find(".iam-role-assignment-card").ClassName);
    }

    /// <summary>Removing the last role sends the empty set, and the role picker stays disabled (and the card busy)
    /// until the save has ended: that is the state a user, and the E2E test, can wait on before leaving the page,
    /// since the box is unticked at once and a page left earlier aborts the request.</summary>
    [Fact]
    public async Task ExistingUser_RoleRemoval_SavesTheEmptySet_AndKeepsThePickerDisabledUntilTheSaveEnds()
    {
        SetupMocks();
        _handler.SetJsonResponse("api/users/1", new UserDto
        {
            Id = 1,
            Username = "testuser",
            Email = "test@example.com",
            IsActive = true,
            Roles = ["Admin"]
        });
        var saveCanEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.SetAsyncJsonResponse<UserDto>(HttpMethod.Put, "api/users/1", async _ =>
        {
            await saveCanEnd.Task;
            return new UserDto { Id = 1, Username = "testuser", Email = "test@example.com", IsActive = true, Roles = [] };
        });
        Services.GetRequiredService<NavigationManager>().NavigateTo("http://localhost/users/1?tab=roles");
        var cut = Render<UserEdit>(parameters => parameters.Add(component => component.Id, 1));
        cut.WaitForState(() => cut.FindAll(".role-assignment-toggle input").Count == 3);

        var admin = cut.FindAll(".role-assignment-toggle")
            .Single(toggle => toggle.TextContent.Trim() == "Admin")
            .QuerySelector("input")!;
        Assert.True(admin.HasAttribute("checked"));
        await cut.InvokeAsync(() => admin.Change(false));

        // Unticked at once, but the save is still pending: nothing can be toggled and the card is busy.
        cut.WaitForAssertion(() => Assert.DoesNotContain(cut.FindAll(".role-assignment-toggle input"), input => input.HasAttribute("checked")));
        Assert.All(cut.FindAll(".role-assignment-toggle input"), input => Assert.True(input.HasAttribute("disabled")));
        Assert.Contains("iam-autosave-busy", cut.Find(".iam-role-assignment-card").ClassName);
        var request = Assert.Single(_handler.RequestDetails, request => request.Method == "PUT" && request.Url.Contains("api/users/1"));
        Assert.Contains("\"roles\":[]", request.Body);

        saveCanEnd.SetResult();
        cut.WaitForAssertion(() => Assert.DoesNotContain("iam-autosave-busy", cut.Find(".iam-role-assignment-card").ClassName));
        Assert.All(cut.FindAll(".role-assignment-toggle input"), input => Assert.False(input.HasAttribute("disabled")));
        Assert.Contains(Services.Toasts(), message => message.Severity == LyraSeverity.Success && message.Detail == "UserSaved");
    }

    [Fact]
    public async Task ExistingUser_RoleSave_PreservesSavedRolesWhenPermissionRefreshIsUnauthorized()
    {
        SetupMocks();
        _handler.SetJsonResponse("api/users/1", new UserDto
        {
            Id = 1,
            Username = "admin",
            Email = "admin@example.com",
            IsActive = true,
            Roles = ["Viewer"]
        });
        _handler.SetJsonResponse(HttpMethod.Put, "api/users/1", new UserDto
        {
            Id = 1,
            Username = "admin",
            Email = "admin@example.com",
            IsActive = true,
            Roles = ["Viewer", "Admin"]
        });
        Services.GetRequiredService<NavigationManager>()
            .NavigateTo("http://localhost/users/1?tab=roles");
        var cut = Render<UserEdit>(parameters => parameters.Add(component => component.Id, 1));
        cut.WaitForState(() => cut.FindAll(".role-assignment-picker").Count == 1);
        _handler.SetResponse(
            HttpMethod.Get,
            "api/users/1/effective-permissions",
            System.Net.HttpStatusCode.Unauthorized);

        var picker = cut.FindComponent<RoleAssignmentPicker>();
        await cut.InvokeAsync(() =>
            picker.Instance.SelectedRolesChanged.InvokeAsync(["Viewer", "Admin"]));

        var model = typeof(UserEdit).GetField("_model", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(cut.Instance)!;
        var roles = (List<string>)model.GetType().GetProperty("Roles")!.GetValue(model)!;
        Assert.Equal(["Viewer", "Admin"], roles);
        Assert.Contains(Services.Toasts(),
            message => message.Severity == LyraSeverity.Warning
                       && message.Detail == "UserRolesSavedPermissionRefreshUnauthorized");
    }

    /// <summary>O-18: production 2026-12-05 11:11, PUT /api/users/7 refused ten times with 409 "An organization keeps
    /// at least one Owner": the page said "save failed, try again" and reported each refusal as a client error. The
    /// reader now gets the server's reason under a "save refused" title, and nothing is reported.</summary>
    [Fact]
    public async Task O18_ARoleSaveTheServerRefuses_ShowsItsReason_AndIsNotReportedAsAClientError()
    {
        const string reason = "An organization keeps at least one Owner (Organization Admin): promote another member first.";
        SetupMocks();
        _handler.SetJsonResponse(HttpMethod.Put, "api/users/1", new ApiError { Message = reason }, System.Net.HttpStatusCode.Conflict);
        Services.GetRequiredService<NavigationManager>().NavigateTo("http://localhost/users/1?tab=roles");
        var cut = Render<UserEdit>(parameters => parameters.Add(component => component.Id, 1));
        cut.WaitForState(() => cut.FindAll(".role-assignment-picker").Count == 1);

        var picker = cut.FindComponent<RoleAssignmentPicker>();
        await cut.InvokeAsync(() => picker.Instance.SelectedRolesChanged.InvokeAsync(["Viewer", "Admin"]));

        Assert.Contains(_handler.RequestsSnapshot(), request =>
            request.Method == "PUT" && request.Url.Contains("api/users/1", StringComparison.Ordinal));
        Assert.Contains(Services.Toasts(), toast =>
            toast.Severity == LyraSeverity.Warning && toast.Summary == "SaveRefused" && toast.Detail == reason);
        Assert.DoesNotContain(Services.Toasts(), toast => toast.Severity == LyraSeverity.Danger);
        Assert.DoesNotContain(_handler.RequestsSnapshot(), request => request.Url.Contains("api/client-errors", StringComparison.Ordinal));
    }

    /// <summary>A 409 the caller says itself no longer passes through the global notifier, which used to translate
    /// a known refusal code: the caller translates it too, so the reader never gets the server's English sentence.</summary>
    [Theory]
    [InlineData(UserErrorCodes.EmailInUse, "This e-mail address is already used by another account.", "UserEmailInUse")]
    [InlineData(OrganizationErrorCodes.LastOwner,
        "An organization keeps at least one Owner (Organization Admin): promote another member first.", "OrganizationLastOwner")]
    public async Task ARoleSaveRefusedWithAKnownCode_ShowsTheLocalizedText_NotTheServersEnglish(
        string code, string serverMessage, string resourceKey)
    {
        SetupMocks();
        _handler.SetJsonResponse(HttpMethod.Put, "api/users/1",
            new ApiError { Message = serverMessage, Code = code }, System.Net.HttpStatusCode.Conflict);
        Services.GetRequiredService<NavigationManager>().NavigateTo("http://localhost/users/1?tab=roles");
        var cut = Render<UserEdit>(parameters => parameters.Add(component => component.Id, 1));
        cut.WaitForState(() => cut.FindAll(".role-assignment-picker").Count == 1);

        var picker = cut.FindComponent<RoleAssignmentPicker>();
        await cut.InvokeAsync(() => picker.Instance.SelectedRolesChanged.InvokeAsync(["Viewer", "Admin"]));

        Assert.Contains(Services.Toasts(), toast =>
            toast.Severity == LyraSeverity.Warning && toast.Summary == "SaveRefused" && toast.Detail == resourceKey);
        Assert.DoesNotContain(Services.Toasts(), toast => toast.Detail == serverMessage);
    }

    [Fact]
    public async Task ExistingUser_RoleSave_ReportsUnexpectedPermissionRefreshFailureWithoutRollback()
    {
        SetupMocks();
        _handler.SetJsonResponse(HttpMethod.Put, "api/users/1", new UserDto
        {
            Id = 1,
            Username = "testuser",
            Email = "test@example.com",
            IsActive = true,
            Roles = ["Viewer", "Admin"]
        });
        Services.GetRequiredService<NavigationManager>()
            .NavigateTo("http://localhost/users/1?tab=roles");
        var cut = Render<UserEdit>(parameters => parameters.Add(component => component.Id, 1));
        cut.WaitForState(() => cut.FindAll(".role-assignment-picker").Count == 1);
        _handler.SetResponse(
            HttpMethod.Get,
            "api/users/1/effective-permissions",
            System.Net.HttpStatusCode.InternalServerError);

        var picker = cut.FindComponent<RoleAssignmentPicker>();
        await cut.InvokeAsync(() =>
            picker.Instance.SelectedRolesChanged.InvokeAsync(["Viewer", "Admin"]));

        var model = typeof(UserEdit).GetField("_model", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(cut.Instance)!;
        var roles = (List<string>)model.GetType().GetProperty("Roles")!.GetValue(model)!;
        Assert.Equal(["Viewer", "Admin"], roles);
        Assert.Contains(Services.Toasts(),
            message => message.Severity == LyraSeverity.Warning
                       && message.Detail == "UserRolesSavedPermissionRefreshFailed");
    }

    // --- OnSubmit ---

    [Fact]
    public async Task OnSubmit_ExistingUser_UpdatesUser()
    {
        SetupMocks();

        var cut = Render<UserEdit>(p => p.Add(x => x.Id, 1));

        var method = typeof(UserEdit).GetMethod("OnSubmit", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)method.Invoke(cut.Instance, [])!;

        // The edit path issues a PUT to api/users/1 (the update the test name promises).
        Assert.Contains(_handler.Requests, r => r.Method == "PUT" && r.Url.Contains("api/users/1"));
    }

    [Fact]
    public async Task ActiveToggle_DeactivationCancelled_DoesNotUpdateAndRestoresToggle()
    {
        SetupMocks();
        var cut = Render<UserEdit>(parameters => parameters.Add(component => component.Id, 1));
        cut.WaitForState(() => !cut.Markup.Contains("rz-progressbar-circular"));
        var activeToggle = cut.FindComponents<LyraSwitch<bool>>()
            .Single(toggle => toggle.Find("button").TextContent.Contains("Active", StringComparison.Ordinal));
        var dialog = Services.GetRequiredService<LyraDialogService>();
        var change = cut.InvokeAsync(() => activeToggle.Instance.ValueChanged.InvokeAsync(false));
        await cut.InvokeAsync(() => dialog.Close(false));
        await change;

        Assert.DoesNotContain(_handler.Requests, request => request.Method == "PUT");
        Assert.Equal("true", cut.FindAll("button.lyra-switch")
            .Single(toggle => toggle.TextContent.Contains("Active", StringComparison.Ordinal))
            .GetAttribute("aria-checked"));
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.InternalServerError)]
    [InlineData(System.Net.HttpStatusCode.NotFound)]
    public async Task MustChangePasswordToggle_ARefusedSave_PutsTheSwitchBack(System.Net.HttpStatusCode status)
    {
        SetupMocks();
        _handler.SetResponse(HttpMethod.Put, "api/users/1", status);
        var cut = Render<UserEdit>(parameters => parameters.Add(component => component.Id, 1));
        cut.WaitForState(() => !cut.Markup.Contains("rz-progressbar-circular"));
        var mustChange = cut.FindComponents<LyraSwitch<bool>>()
            .Single(toggle => toggle.Find("button").TextContent.Contains("MustChangePassword", StringComparison.Ordinal));

        await cut.InvokeAsync(() => mustChange.Instance.ValueChanged.InvokeAsync(true));

        Assert.Contains(_handler.Requests, request => request.Method == "PUT" && request.Url.Contains("api/users/1", StringComparison.Ordinal));
        Assert.Equal("false", cut.FindAll("button.lyra-switch")
            .Single(toggle => toggle.TextContent.Contains("MustChangePassword", StringComparison.Ordinal))
            .GetAttribute("aria-checked"));
        Assert.DoesNotContain(Services.Toasts(), toast => toast.Severity == LyraSeverity.Success);
    }

    [Fact]
    public async Task ActiveToggle_DeactivationConfirmed_UpdatesImmediately()
    {
        SetupMocks();
        var cut = Render<UserEdit>(parameters => parameters.Add(component => component.Id, 1));
        cut.WaitForState(() => !cut.Markup.Contains("rz-progressbar-circular"));
        var dialog = Services.GetRequiredService<LyraDialogService>();
        var activeToggle = cut.FindComponents<LyraSwitch<bool>>()
            .Single(toggle => toggle.Find("button").TextContent.Contains("Active", StringComparison.Ordinal));
        var change = cut.InvokeAsync(() => activeToggle.Instance.ValueChanged.InvokeAsync(false));
        await cut.InvokeAsync(() => dialog.Close(new UserPipelineHandover(null, false)));
        await change;

        Assert.Contains(_handler.Requests, request =>
            request.Method == "PUT" && request.Url.Contains("api/users/1", StringComparison.Ordinal));
    }

    /// <summary>The deactivation names who takes the user's pipelines over, in the same
    /// request.</summary>
    [Fact]
    public async Task ActiveToggle_DeactivationWithPipelineHandover_SendsTheTransferTarget()
    {
        SetupMocks();
        var cut = Render<UserEdit>(parameters => parameters.Add(component => component.Id, 1));
        cut.WaitForState(() => !cut.Markup.Contains("rz-progressbar-circular"));
        var dialog = Services.GetRequiredService<LyraDialogService>();
        var activeToggle = cut.FindComponents<LyraSwitch<bool>>()
            .Single(toggle => toggle.Find("button").TextContent.Contains("Active", StringComparison.Ordinal));
        var change = cut.InvokeAsync(() => activeToggle.Instance.ValueChanged.InvokeAsync(false));
        await cut.InvokeAsync(() => dialog.Close(new UserPipelineHandover("root", false)));
        await change;

        Assert.Contains(_handler.RequestDetails, request =>
            request.Method == "PUT" && request.Url.Contains("api/users/1", StringComparison.Ordinal)
            && request.Body!.Contains("\"transferPipelinesToUsername\":\"root\"", StringComparison.Ordinal)
            && request.Body.Contains("\"isActive\":false", StringComparison.Ordinal));
    }

    /// <summary>A dismissed deactivation dialog changes nothing.</summary>
    [Fact]
    public async Task ActiveToggle_DeactivationDismissed_SendsNothing()
    {
        SetupMocks();
        var cut = Render<UserEdit>(parameters => parameters.Add(component => component.Id, 1));
        cut.WaitForState(() => !cut.Markup.Contains("rz-progressbar-circular"));
        var dialog = Services.GetRequiredService<LyraDialogService>();
        var activeToggle = cut.FindComponents<LyraSwitch<bool>>()
            .Single(toggle => toggle.Find("button").TextContent.Contains("Active", StringComparison.Ordinal));
        var change = cut.InvokeAsync(() => activeToggle.Instance.ValueChanged.InvokeAsync(false));
        await cut.InvokeAsync(() => dialog.Close());
        await change;

        Assert.DoesNotContain(_handler.Requests, request => request.Method == "PUT");
    }

    /// <summary>The deletion forced past owned pipelines says so to the API.</summary>
    [Fact]
    public async Task OnDelete_ForcedHandover_SendsForce()
    {
        SetupMocks();
        _handler.SetResponse(HttpMethod.Delete, "api/users/1", System.Net.HttpStatusCode.NoContent);
        var cut = Render<UserEdit>(parameters => parameters.Add(component => component.Id, 1));
        cut.WaitForState(() => !cut.Markup.Contains("rz-progressbar-circular"));
        var dialog = Services.GetRequiredService<LyraDialogService>();
        var method = typeof(UserEdit).GetMethod("OnDelete", BindingFlags.NonPublic | BindingFlags.Instance)!;

        var task = cut.InvokeAsync(() => (Task)method.Invoke(cut.Instance, [])!);
        await cut.InvokeAsync(() => dialog.Close(new UserPipelineHandover(null, true)));
        await task;

        Assert.Contains(_handler.Requests, request =>
            request.Method == "DELETE" && request.Url.EndsWith("api/users/1?force=true", StringComparison.Ordinal));
    }

    [Fact]
    public void OrganizationsDeepLink_LoadsEveryServerPage()
    {
        SetupMocks();
        _handler.SetJsonResponse("api/users/1/organizations", new List<Aetheus.Shared.Components.Organizations.UserOrganizationDto>());
        _handler.SetJsonResponse("api/organizations?page=1&pageSize=200", new PaginatedResult<Aetheus.Shared.Components.Organizations.OrganizationDto>
        {
            Items = [new Aetheus.Shared.Components.Organizations.OrganizationDto(10, "First", "first", "", 0, 0, default, default)],
            TotalCount = 201,
            Page = 1,
            PageSize = 200
        });
        _handler.SetJsonResponse("api/organizations?page=2&pageSize=200", new PaginatedResult<Aetheus.Shared.Components.Organizations.OrganizationDto>
        {
            Items = [new Aetheus.Shared.Components.Organizations.OrganizationDto(11, "Last", "last", "", 0, 0, default, default)],
            TotalCount = 201,
            Page = 2,
            PageSize = 200
        });
        Services.GetRequiredService<NavigationManager>().NavigateTo("/users/1?tab=organizations");

        var cut = Render<UserEdit>(parameters => parameters.Add(component => component.Id, 1));

        cut.WaitForAssertion(() => Assert.Contains(_handler.Requests, request =>
            request.Url.Contains("api/organizations?page=2&pageSize=200", StringComparison.Ordinal)));
        var organizations = cut.Instance.Orgs.AvailableOrgs;
        Assert.Equal(2, organizations.Count);
    }

    [Fact]
    public async Task OnDelete_FailedStatusDoesNotNavigate()
    {
        SetupMocks();
        _handler.SetResponse(HttpMethod.Delete, "api/users/1", System.Net.HttpStatusCode.Conflict);
        var cut = Render<UserEdit>(parameters => parameters.Add(component => component.Id, 1));
        cut.WaitForState(() => !cut.Markup.Contains("rz-progressbar-circular"));
        var nav = Services.GetRequiredService<Bunit.TestDoubles.BunitNavigationManager>();
        var dialog = Services.GetRequiredService<LyraDialogService>();
        var method = typeof(UserEdit).GetMethod("OnDelete", BindingFlags.NonPublic | BindingFlags.Instance)!;

        var task = cut.InvokeAsync(() => (Task)method.Invoke(cut.Instance, [])!);
        await cut.InvokeAsync(() => dialog.Close(new UserPipelineHandover(null, false)));
        await task;

        Assert.Contains(_handler.Requests, request =>
            request.Method == "DELETE" && request.Url.EndsWith("api/users/1", StringComparison.Ordinal));
        Assert.False(nav.Uri.EndsWith("/users", StringComparison.Ordinal));
        // O-21: the refusal says so as a "save refused" warning, not an error reported as a client error.
        Assert.Contains(Services.Toasts(),
            message => message.Severity == LyraSeverity.Warning && message.Summary == "SaveRefused");
    }

    // --- FRONT-024: the account shown is the account acted on ---

    private void SetupAccount(int id, string username)
    {
        _handler.SetJsonResponse(HttpMethod.Get, $"api/users/{id}", new UserDto { Id = id, Username = username, IsActive = true });
        _handler.SetJsonResponse(HttpMethod.Get, $"api/users/{id}/effective-permissions", new UserPermissionSummaryDto());
    }

    private static UserDto? DisplayedUser(IRenderedComponent<UserEdit> cut) =>
        (UserDto?)typeof(UserEdit).GetField("_user", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cut.Instance);

    [Fact]
    public async Task LateAnswerForThePreviousAccount_IsDropped_AndPasswordAndDeleteTargetTheDisplayedOne()
    {
        SetupRoles("Admin");
        var aliceAnswer = new TaskCompletionSource<UserDto>();
        _handler.SetAsyncJsonResponse(HttpMethod.Get, "api/users/1", _ => aliceAnswer.Task);
        _handler.SetJsonResponse(HttpMethod.Get, "api/users/1/effective-permissions", new UserPermissionSummaryDto());
        SetupAccount(2, "bob");
        _handler.SetResponse(HttpMethod.Post, "api/users/2/change-password", System.Net.HttpStatusCode.NoContent);
        _handler.SetResponse(HttpMethod.Delete, "api/users/2", System.Net.HttpStatusCode.NoContent);
        var cut = Render<UserEdit>(p => p.Add(x => x.Id, 1));

        cut.Render(p => p.Add(x => x.Id, 2));
        cut.WaitForAssertion(() => Assert.Equal("bob", DisplayedUser(cut)?.Username));
        aliceAnswer.SetResult(new UserDto { Id = 1, Username = "alice", IsActive = true });
        // Let the late answer travel through the client and back onto the renderer before looking.
        await Task.Delay(300, Xunit.TestContext.Current.CancellationToken);
        await cut.InvokeAsync(() => { });

        Assert.Equal("bob", DisplayedUser(cut)?.Username);
        Assert.DoesNotContain("alice", cut.Markup);
        SetFormValue(cut.Instance, "_passwordChange", "NewPassword", "correct-horse-battery");
        await cut.InvokeAsync(() => InvokeFormSubmitAsync(cut.Instance, "OnChangePassword", "_passwordChange"));
        var dialog = Services.GetRequiredService<LyraDialogService>();
        var delete = cut.InvokeAsync(() => (Task)typeof(UserEdit).GetMethod("OnDelete", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(cut.Instance, [])!);
        await cut.InvokeAsync(() => dialog.Close(new UserPipelineHandover(null, false)));
        await delete;

        Assert.Contains(_handler.Requests, r => r.Method == "POST" && r.Url.EndsWith("api/users/2/change-password", StringComparison.Ordinal));
        Assert.Contains(_handler.Requests, r => r.Method == "DELETE" && r.Url.EndsWith("api/users/2", StringComparison.Ordinal));
        Assert.DoesNotContain(_handler.Requests, r => r.Method != "GET" && r.Url.Contains("api/users/1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FailedLoadOfTheNextAccount_LeavesNothingToActOn()
    {
        SetupRoles("Admin");
        SetupAccount(1, "alice");
        _handler.SetResponse(HttpMethod.Get, "api/users/2", System.Net.HttpStatusCode.InternalServerError);
        _handler.SetJsonResponse(HttpMethod.Get, "api/users/2/effective-permissions", new UserPermissionSummaryDto());
        var cut = Render<UserEdit>(p => p.Add(x => x.Id, 1));
        cut.WaitForAssertion(() => Assert.Equal("alice", DisplayedUser(cut)?.Username));

        cut.Render(p => p.Add(x => x.Id, 2));
        cut.WaitForAssertion(() => Assert.Contains(_handler.Requests, r => r.Url.EndsWith("api/users/2", StringComparison.Ordinal)));

        Assert.Null(DisplayedUser(cut));
        Assert.DoesNotContain("alice", cut.Markup);
        var delete = cut.InvokeAsync(() => (Task)typeof(UserEdit).GetMethod("OnDelete", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(cut.Instance, [])!);
        await delete;
        SetFormValue(cut.Instance, "_passwordChange", "NewPassword", "correct-horse-battery");
        await cut.InvokeAsync(() => InvokeFormSubmitAsync(cut.Instance, "OnChangePassword", "_passwordChange"));

        Assert.DoesNotContain(_handler.Requests, r => r.Method is "DELETE" or "POST");
    }

    [Fact]
    public async Task DeleteConfirmedAfterTheRouteMovedToAnotherAccount_DeletesNobody()
    {
        SetupRoles("Admin");
        SetupAccount(1, "alice");
        SetupAccount(2, "bob");
        var cut = Render<UserEdit>(p => p.Add(x => x.Id, 1));
        cut.WaitForAssertion(() => Assert.Equal("alice", DisplayedUser(cut)?.Username));
        var dialog = Services.GetRequiredService<LyraDialogService>();
        var delete = cut.InvokeAsync(() => (Task)typeof(UserEdit).GetMethod("OnDelete", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(cut.Instance, [])!);

        cut.Render(p => p.Add(x => x.Id, 2));
        cut.WaitForAssertion(() => Assert.Equal("bob", DisplayedUser(cut)?.Username));
        await cut.InvokeAsync(() => dialog.Close(new UserPipelineHandover(null, false)));
        await delete;

        Assert.DoesNotContain(_handler.Requests, r => r.Method == "DELETE");
    }

    // --- R-14: send a new set-password link ---

    private async Task<IRenderedComponent<UserEdit>> SendLinkAsync()
    {
        SetupMocks();
        var cut = Render<UserEdit>(p => p.Add(x => x.Id, 1));
        cut.WaitForState(() => DisplayedUser(cut) is not null);
        await cut.InvokeAsync(() => (Task)typeof(UserEdit).GetMethod("OnSendPasswordLink", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(cut.Instance, [])!);
        return cut;
    }

    private static T? Field<T>(IRenderedComponent<UserEdit> cut, string name) =>
        (T?)typeof(UserEdit).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cut.Instance);

    [Fact]
    public async Task SendPasswordLink_ASentMail_PostsForTheUser_AndToastsSuccess()
    {
        _handler.SetJsonResponse(HttpMethod.Post, "api/auth/users/1/password-link",
            new WelcomeMailResultDto { Status = WelcomeMailStatus.Sent, To = "test@example.com" });

        var cut = await SendLinkAsync();

        Assert.Contains(_handler.Requests, r => r.Method == "POST" && r.Url.EndsWith("api/auth/users/1/password-link", StringComparison.Ordinal));
        Assert.Equal(WelcomeMailStatus.Sent, Field<WelcomeMailResultDto>(cut, "_linkResult")!.Status);
        Assert.Contains(Services.Toasts(), toast => toast.Severity == LyraSeverity.Success && toast.Detail == "PasswordLinkMailSent");
    }

    [Fact]
    public async Task SendPasswordLink_AMailThatDidNotLeave_IsKept_AndNeverToastedAsSuccess()
    {
        _handler.SetJsonResponse(HttpMethod.Post, "api/auth/users/1/password-link",
            new WelcomeMailResultDto { Status = WelcomeMailStatus.Failed, To = "test@example.com", Message = "554 relay refused" });

        var cut = await SendLinkAsync();

        Assert.Equal(WelcomeMailStatus.Failed, Field<WelcomeMailResultDto>(cut, "_linkResult")!.Status);
        Assert.DoesNotContain(Services.Toasts(), toast => toast.Severity == LyraSeverity.Success);
        Assert.Contains(Services.Toasts(), toast => toast.Severity == LyraSeverity.Warning
            && toast.Summary == "MailNotSent" && toast.Detail == "PasswordLinkMailFailed");
    }

    [Fact]
    public async Task SendPasswordLink_NoMailSenderConfigured_NotifiesThatNoMailLeft()
    {
        // R-64: without any mail server the action still answers, and the administrator is told no mail was sent.
        _handler.SetJsonResponse(HttpMethod.Post, "api/auth/users/1/password-link",
            new WelcomeMailResultDto { Status = WelcomeMailStatus.NotConfigured, Reason = WelcomeMailReason.NoSender, To = "test@example.com" });

        var cut = await SendLinkAsync();

        Assert.Equal(WelcomeMailStatus.NotConfigured, Field<WelcomeMailResultDto>(cut, "_linkResult")!.Status);
        Assert.Contains(Services.Toasts(), toast => toast.Severity == LyraSeverity.Warning
            && toast.Summary == "MailNotSent" && toast.Detail == "PasswordLinkMailNoSender");
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.TooManyRequests, "SendPasswordLinkTooMany")]
    [InlineData(System.Net.HttpStatusCode.Conflict, "SendPasswordLinkRefused")]
    public async Task SendPasswordLink_ARefusal_SaysWhy(System.Net.HttpStatusCode status, string message)
    {
        _handler.SetJsonResponse(HttpMethod.Post, "api/auth/users/1/password-link", new ApiError { Message = "refused" }, status);

        var cut = await SendLinkAsync();

        Assert.Null(Field<WelcomeMailResultDto>(cut, "_linkResult"));
        Assert.Equal(message, Field<string>(cut, "_linkError"));
        Assert.DoesNotContain(Services.Toasts(), toast => toast.Severity == LyraSeverity.Success);
    }

    // --- OnChangePassword ---

    [Fact]
    public async Task OnChangePassword_ShortPassword_MakesNoRequest()
    {
        SetupMocks();
        var cut = Render<UserEdit>(p => p.Add(x => x.Id, 1));

        SetFormValue(cut.Instance, "_passwordChange", "NewPassword", "ab");
        await InvokeFormSubmitAsync(cut.Instance, "OnChangePassword", "_passwordChange");

        // A < 6 char password fails the length guard - no change-password call is sent.
        Assert.DoesNotContain(_handler.Requests, r => r.Url.Contains("change-password"));
    }

    [Fact]
    public void SecurityPassword_InvalidSubmit_ShowsWarningNotification()
    {
        SetupMocks();
        Services.GetRequiredService<NavigationManager>().NavigateTo("/users/1?tab=security");
        var cut = Render<UserEdit>(p => p.Add(x => x.Id, 1));
        cut.WaitForState(() => !cut.Markup.Contains("rz-progressbar-circular"));
        cut.Find("input[type='password']").Input("short");
        BunitTestHelper.Interactive(this);

        cut.Find("form").Submit();

        Assert.Contains(Services.Toasts(),
            message => message.Severity == LyraSeverity.Warning);
        Assert.DoesNotContain(_handler.Requests, request => request.Url.Contains("change-password"));
    }

    [Fact]
    public async Task SecurityPassword_NativeInput_UpdatesRuleFeedbackImmediately()
    {
        SetupMocks();
        Services.GetRequiredService<NavigationManager>().NavigateTo("/users/1?tab=security");
        var cut = Render<UserEdit>(p => p.Add(x => x.Id, 1));
        cut.WaitForState(() => !cut.Markup.Contains("rz-progressbar-circular"));
        cut.WaitForState(() => cut.FindAll("input[type='password']").Count == 1);

        var password = cut.Find("input[type='password']");
        password.Input("correct-horse-battery");

        cut.WaitForAssertion(() =>
            Assert.Contains("lyra-u-text-success", cut.Find(".lyra-u-text-success").ClassList));
        Assert.Equal("correct-horse-battery",
            GetFormValue<string>(cut.Instance, "_passwordChange", "NewPassword"));
    }

    // --- GetPermissionBadgeStyle ---

    [Theory]
    [InlineData(Permission.Admin, LyraTone.Danger)]
    [InlineData(Permission.Write, LyraTone.Warning)]
    [InlineData(Permission.Read, LyraTone.Accent)]
    public void GetPermissionBadgeStyle_ReturnsExpected(Permission perm, LyraTone expected)
    {
        var method = typeof(UserEdit).GetMethod("GetPermissionBadgeStyle", BindingFlags.NonPublic | BindingFlags.Static)!;
        var result = (LyraTone)method.Invoke(null, [perm])!;
        Assert.Equal(expected, result);
    }

    // --- User with permissions ---

    [Fact]
    public void EditUser_WithEffectivePermissions_ShowsPermissionTable()
    {
        SetupRoles("Admin", "Viewer");
        _handler.SetJsonResponse("api/users/4", new UserDto
        {
            Id = 4,
            Username = "permuser",
            IsActive = true,
            Roles = ["Admin"]
        });
        _handler.SetJsonResponse("api/users/4/effective-permissions", new UserPermissionSummaryDto
        {
            EffectivePermissions =
            [
                new EffectivePermissionDto { ResourceType = ResourceType.Server, Permission = Permission.Admin },
                new EffectivePermissionDto { ResourceType = ResourceType.Pipeline, Permission = Permission.Write },
                new EffectivePermissionDto { ResourceType = ResourceType.Project, Permission = Permission.Read }
            ]
        });

        var cut = Render<UserEdit>(p => p.Add(x => x.Id, 4));
        cut.WaitForState(() =>
            typeof(UserEdit).GetField("_effectivePermissions", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cut.Instance) is not null);

        // All three stubbed effective permissions are loaded for the permission table.
        var perms = (List<EffectivePermissionDto>?)typeof(UserEdit)
            .GetField("_effectivePermissions", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cut.Instance);
        Assert.NotNull(perms);
        Assert.Equal(3, perms!.Count);
    }

    [Fact]
    public void OrganizationRowControls_DoNotReachTheRow()
    {
        // SITE-FUNC-HOME-CAPABILITY-001: a link, button or form control in a clickable row stops click and
        // Enter/Space, or the row click runs after its own and wins the navigation.
        SetupMocks();
        _handler.SetJsonResponse("api/organizations", new PaginatedResult<OrganizationDto>());
        _handler.SetJsonResponse("api/users/1/organizations", new List<Aetheus.Shared.Components.Organizations.UserOrganizationDto>
        {
            new(4, 8, "Acme", "acme", OrganizationRole.Member)
        });

        var cut = Render<UserEdit>(p => p.Add(x => x.Id, 1));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role='tab']")));
        cut.FindAll("[role='tab']").First(tab => tab.TextContent.Trim() == "Organizations").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(RowEventIsolation.ClickableRows)));

        // The organization link, the role list and the remove button.
        Assert.True(RowEventIsolation.AssertNoRowControlReachesTheRow(cut.FindAll(RowEventIsolation.ClickableRows)) >= 3);
    }
}
