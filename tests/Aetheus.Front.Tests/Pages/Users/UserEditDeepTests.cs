// SPDX-License-Identifier: EUPL-1.2
using System.Reflection;
using Aetheus.Front.Components.Users;
using Aetheus.Front.Tests.Architecture;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Users;

public class UserEditDeepTests : BunitContext
{
    private static readonly BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
    private readonly BunitTestHelper.TestHandler _handler;

    public UserEditDeepTests()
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

    private void SetupExistingUser(int id = 5)
    {
        SetupRoles("Admin", "Contributor", "Reader");
        _handler.SetJsonResponse($"api/users/{id}", new UserDto
        {
            Id = id,
            Username = "tester",
            Email = "tester@example.com",
            IsActive = true,
            Roles = ["Contributor"]
        });
        _handler.SetJsonResponse($"api/users/{id}/effective-permissions", new UserPermissionSummaryDto
        {
            EffectivePermissions = [
                new EffectivePermissionDto { ResourceType = ResourceType.Server, Permission = Permission.Read }
            ]
        });
    }

    [Fact]
    public void Renders_EditForm_ForExistingUser()
    {
        SetupExistingUser();
        var cut = Render<UserEdit>(p => p.Add(x => x.Id, 5));
        cut.WaitForState(() => !cut.Markup.Contains("rz-progressbar-circular"));

        // The existing user is fetched (GET api/users/5) and mapped into the edit model.
        Assert.Contains(_handler.Requests, r => r.Method == "GET" && r.Url.Contains("api/users/5"));
        var model = typeof(UserEdit).GetField("_model", Priv)!.GetValue(cut.Instance)!;
        var username = (string)model.GetType().GetProperty("Username")!.GetValue(model)!;
        Assert.Equal("tester", username);
    }

    [Fact]
    public async Task OnSubmit_ExistingUser_UpdatesUser()
    {
        SetupExistingUser();
        _handler.SetJsonResponse("api/users/5", new UserDto { Id = 5, Username = "tester", Email = "tester@example.com", IsActive = true, Roles = ["Contributor"] });
        var cut = Render<UserEdit>(p => p.Add(x => x.Id, 5));
        cut.WaitForState(() => !cut.Markup.Contains("rz-progressbar-circular"));

        var method = typeof(UserEdit).GetMethod("OnSubmit", Priv)!;
        await cut.InvokeAsync(async () => await (Task)method.Invoke(cut.Instance, [])!);

        // Existing-user path issues an update PUT to api/users/5.
        Assert.Contains(_handler.Requests, r => r.Method == "PUT" && r.Url.Contains("api/users/5"));
    }

    [Fact]
    public async Task OnSubmit_CurrentUser_RefreshesLivePermissionService()
    {
        SetupExistingUser();
        _handler.SetJsonResponse("api/users/5", new UserDto
        {
            Id = 5,
            Username = "tester",
            IsActive = true,
            Roles = ["Contributor"]
        });
        _handler.SetJsonResponse(
            HttpMethod.Get,
            "api/users/5/effective-permissions",
            new UserPermissionSummaryDto
            {
                EffectivePermissions =
                [
                    new EffectivePermissionDto
                    {
                        ResourceType = ResourceType.Server,
                        Permission = Permission.Read
                    }
                ]
            });
        var auth = Services.GetRequiredService<AuthStateProvider>();
        await auth.LoginAsync(CreateJwt("tester"));
        Assert.Equal("tester", auth.Username);
        var permissions = Services.GetRequiredService<PermissionService>();
        permissions.SetPermissions([], false);
        var roundTrip = await Services.GetRequiredService<ApiClient>()
            .Auth.GetUserEffectivePermissionsAsync(5, Xunit.TestContext.Current.CancellationToken);
        Assert.NotEmpty(roundTrip!.EffectivePermissions);

        var cut = Render<UserEdit>(p => p.Add(x => x.Id, 5));
        cut.WaitForState(() => cut.Instance.EditedUsername is not null);
        Assert.Equal("tester", cut.Instance.EditedUsername);
        Assert.True(cut.Instance.IsEditingCurrentUser);
        Assert.Equal("tester", auth.Username);
        _handler.Requests.Clear();

        await cut.InvokeAsync(cut.Instance.OnSubmit);

        Assert.Contains(
            _handler.Requests,
            request => request.Method == "GET"
                && request.Url.Contains("api/users/5/effective-permissions", StringComparison.Ordinal));
        Assert.Contains(
            permissions.GetPermissions(),
            permission => permission.ResourceType == ResourceType.Server
                && permission.Permission == Permission.Read);
        Assert.True(permissions.CanReadAny(ResourceType.Server));
    }

    private static string CreateJwt(string username)
    {
        var header = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{\"alg\":\"HS256\"}"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var payload = Convert.ToBase64String(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            sub = username,
            role = "Admin",
            unique_name = username,
            exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()
        }))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{header}.{payload}.sig";
    }

    [Fact]
    public async Task OnChangePassword_EmptyPassword_Returns()
    {
        SetupExistingUser();
        var cut = Render<UserEdit>(p => p.Add(x => x.Id, 5));
        cut.WaitForState(() => !cut.Markup.Contains("rz-progressbar-circular"));

        SetFormValue(cut.Instance, "_passwordChange", "NewPassword", "");
        await cut.InvokeAsync(() => InvokeFormSubmitAsync(cut.Instance, "OnChangePassword", "_passwordChange"));

        // An empty password short-circuits before the change-password call is made.
        Assert.DoesNotContain(_handler.Requests, r => r.Url.Contains("change-password"));
    }

    [Fact]
    public async Task OnChangePassword_ValidPassword_CallsApi()
    {
        SetupExistingUser();
        _handler.SetResponse("api/users/5/change-password", System.Net.HttpStatusCode.OK);
        var cut = Render<UserEdit>(p => p.Add(x => x.Id, 5));
        cut.WaitForState(() => !cut.Markup.Contains("rz-progressbar-circular"));

        SetFormValue(cut.Instance, "_passwordChange", "NewPassword", "newpassword1");
        await cut.InvokeAsync(() => InvokeFormSubmitAsync(cut.Instance, "OnChangePassword", "_passwordChange"));

        // A valid password triggers the change-password POST to api/users/5/change-password.
        Assert.Contains(_handler.Requests, r => r.Method == "POST" && r.Url.Contains("api/users/5/change-password"));
    }

    private IRenderedComponent<UserEdit> RenderSecurityTab()
    {
        SetupExistingUser();
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("http://localhost/users/5?tab=security");
        var cut = Render<UserEdit>(p => p.Add(x => x.Id, 5));
        cut.WaitForElement(".user-password-row");
        return cut;
    }

    // ORG25-8: the placeholder of the organization to add was cut by the field's content width.
    [Fact]
    public void OrganizationToAdd_HasAFieldWideEnoughForItsPlaceholder()
    {
        SetupExistingUser();
        _handler.SetJsonResponse("api/users/5/organizations", new List<Aetheus.Shared.Components.Organizations.UserOrganizationDto>());
        _handler.SetJsonResponse("api/organizations?page=1&pageSize=200",
            new PaginatedResult<Aetheus.Shared.Components.Organizations.OrganizationDto> { Items = [], TotalCount = 0 });
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("http://localhost/users/5?tab=organizations");

        var cut = Render<UserEdit>(p => p.Add(x => x.Id, 5));

        cut.WaitForState(() => cut.FindAll("#oe-formfield-pages-users-useredit-1").Count == 1, TimeSpan.FromSeconds(30));
        Assert.NotNull(cut.Find("#oe-formfield-pages-users-useredit-1").Closest(".user-organization-field"));
    }

    private const string NewPasswordInput = "#oe-pages-users-useredit-8";

    // ORG25-9: the message that appeared and left while typing resized the field; the rule line below is the only one.
    [Fact]
    public void NewPassword_TypingATooShortValue_AddsNoMessageToTheForm()
    {
        var cut = RenderSecurityTab();

        cut.Find(NewPasswordInput).Input("abc");

        Assert.Empty(cut.FindAll(".user-password-row ~ .lyra-validation-message, .user-password-row ~ .validation-message, .user-password-row .validation-message, .user-password-row .lyra-validation-message"));
        Assert.DoesNotContain("field NewPassword", cut.Find(".iam-detail-card").TextContent, StringComparison.Ordinal);
        Assert.Equal("user-password-rule", cut.Find(NewPasswordInput).GetAttribute("aria-describedby"));
        Assert.Equal("new-password", cut.Find(NewPasswordInput).GetAttribute("autocomplete"));
        Assert.Equal("100", cut.Find(NewPasswordInput).GetAttribute("maxlength"));
    }

    // ORG25-9: a strong password drawn in the browser, copiable, and sent nowhere until the administrator confirms.
    [Fact]
    public void GeneratePassword_FillsTheFieldWithAStrongValue_AndSendsNothing()
    {
        var cut = RenderSecurityTab();
        Assert.True(cut.FindComponent<LyraCopyButton>().Find("button").HasAttribute("disabled"));
        _handler.Requests.Clear();

        cut.Find("button.user-password-generate").Click();
        var first = cut.Find(NewPasswordInput).GetAttribute("value")!;
        cut.Find("button.user-password-generate").Click();
        var second = cut.Find(NewPasswordInput).GetAttribute("value")!;

        Assert.Equal(20, first.Length);
        Assert.Contains(first, char.IsAsciiLetterLower);
        Assert.Contains(first, char.IsAsciiLetterUpper);
        Assert.Contains(first, char.IsAsciiDigit);
        Assert.Contains(first, character => !char.IsAsciiLetterOrDigit(character));
        Assert.NotEqual(first, second);
        Assert.Equal(second, cut.FindComponent<LyraCopyButton>().Instance.Text);
        Assert.False(cut.FindComponent<LyraCopyButton>().Find("button").HasAttribute("disabled"));
        Assert.Empty(_handler.Requests);
    }

    // ORG25-9: nobody has read a generated password when it becomes the account's: it stays copiable until it is cleared.
    [Fact]
    public async Task GeneratedPassword_StaysCopiableAfterTheChange_UntilTheFieldIsCleared()
    {
        _handler.SetResponse("api/users/5/change-password", System.Net.HttpStatusCode.OK);
        var cut = RenderSecurityTab();
        cut.Find("button.user-password-generate").Click();
        var generated = cut.Find(NewPasswordInput).GetAttribute("value")!;
        Assert.Empty(cut.FindAll(".user-password-kept"));

        await cut.InvokeAsync(() => InvokeFormSubmitAsync(cut.Instance, "OnChangePassword", "_passwordChange"));
        cut.Render();

        Assert.Equal(generated, cut.Find(NewPasswordInput).GetAttribute("value"));
        Assert.Equal("password", cut.Find(NewPasswordInput).GetAttribute("type"));
        Assert.Equal(generated, cut.FindComponent<LyraCopyButton>().Instance.Text);
        Assert.Contains("PasswordChangedStillCopiable", cut.Find(".user-password-kept").TextContent, StringComparison.Ordinal);

        cut.Find(NewPasswordInput).Input(string.Empty);

        Assert.Empty(cut.FindAll(".user-password-kept"));
        Assert.True(cut.FindComponent<LyraCopyButton>().Find("button").HasAttribute("disabled"));
    }

    [Fact]
    public async Task TypedPassword_LeavesTheFieldAfterTheChange()
    {
        _handler.SetResponse("api/users/5/change-password", System.Net.HttpStatusCode.OK);
        var cut = RenderSecurityTab();
        cut.Find(NewPasswordInput).Input("typed-password-1");

        await cut.InvokeAsync(() => InvokeFormSubmitAsync(cut.Instance, "OnChangePassword", "_passwordChange"));
        cut.Render();

        Assert.True(string.IsNullOrEmpty(cut.Find(NewPasswordInput).GetAttribute("value")));
        Assert.Empty(cut.FindAll(".user-password-kept"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CopyPassword_ARefusedClipboardIsSaidOnThePage(bool accepted)
    {
        var clipboard = JSInterop.SetupModule("./_content/LyraEuropa.Blazor/lyraInterop.js");
        clipboard.Setup<bool>("copyText", _ => true).SetResult(accepted);
        var cut = RenderSecurityTab();
        cut.Find("button.user-password-generate").Click();

        cut.FindComponent<LyraCopyButton>().Find("button").Click();

        cut.WaitForAssertion(() => Assert.Equal(accepted ? 0 : 1, Services.Toasts().Count(toast => toast.Summary == "CopyFailed")));
    }

    // ORG25-8: each label of the Information card is centred on its value or badge.
    [Fact]
    public void InformationRows_AreCentredOnOneLine()
    {
        var cut = RenderSecurityTab();

        var rows = cut.FindAll(".user-information > *");

        Assert.Equal(3, rows.Count);
        Assert.All(rows, row => Assert.Contains("lyra-stack--align-center", row.ClassName, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Permission.Admin, LyraTone.Danger)]
    [InlineData(Permission.Write, LyraTone.Warning)]
    [InlineData(Permission.Read, LyraTone.Accent)]
    public void GetPermissionBadgeStyle_ReturnsExpected(Permission permission, LyraTone expected)
    {
        var method = typeof(UserEdit).GetMethod("GetPermissionBadgeStyle", BindingFlags.NonPublic | BindingFlags.Static)!;
        var result = (LyraTone)method.Invoke(null, [permission])!;
        Assert.Equal(expected, result);
    }

    [Fact]
    public void R152_TheFlagSwitches_StayEnabledSoTheyKeepFocus_AndTheValidOutlineSkipsThem()
    {
        SetupExistingUser();
        var cut = Render<UserEdit>(p => p.Add(x => x.Id, 5));
        cut.WaitForState(() => !cut.Markup.Contains("rz-progressbar-circular"));

        var switches = cut.FindAll("button[role='switch']");
        Assert.Equal(2, switches.Count);
        Assert.All(switches, s => Assert.False(s.HasAttribute("disabled")));

        // R1-52: the green outline of a valid modified field must not frame the switch (a button).
        var css = File.ReadAllText(Path.Combine(RepositoryScan.Root, "src", "Aetheus.Front", "wwwroot", "css", "app.css"));
        Assert.Contains(".valid.modified:not([type=checkbox]):not(.lyra-switch)", css, StringComparison.Ordinal);
    }
}
