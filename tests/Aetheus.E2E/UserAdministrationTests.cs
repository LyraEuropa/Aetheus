// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace Aetheus.E2E;

/// <summary>
/// O-21: the administration of users, their roles and organizations, driven through the pages an administrator
/// uses (the lists, the creation pages and dialogs, the detail pages, the confirmations). Each scenario asserts what
/// the UI shows after every step (a row that appears or disappears, a role badge, the page the action lands on); the
/// API client only prepares a user for the role scenario, cross-checks the final state and removes what a failed run
/// left behind. Everything created here is named <c>zz-e2e-</c> plus a run suffix, and only such names are removed.
/// </summary>
[Category("E2E")]
[Category("UserAdministration")]
public class UserAdministrationTests : E2ETestBase
{
    private const string OwnPrefix = "zz-e2e-";

    private readonly List<string> _usernames = [];
    private readonly List<string> _organizationNames = [];
    private readonly List<(string Path, string Column)> _filteredGrids = [];

    private static string NewSuffix() => Guid.NewGuid().ToString("N")[..8];

    [TearDown]
    public async Task RemoveWhatTheTestCreatedAsync()
    {
        // The grids keep their header filters per user: a filter left on a zz-e2e- name would hide rows from every
        // later test that reads these lists.
        foreach (var (path, column) in _filteredGrids.ToList())
        {
            await NavigateToAsync(path);
            await SetGridFilterAsync(path, column, string.Empty);
        }

        using var admin = await CreateAdminClientAsync();
        foreach (var username in _usernames)
        {
            foreach (var id in await FindIdsAsync(admin, "users", "username", username))
                await DeleteLeftoverAsync(admin, $"{BackendUrl}/api/users/{id}");
        }
        foreach (var name in _organizationNames)
        {
            foreach (var id in await FindIdsAsync(admin, "organizations", "name", name))
                await DeleteLeftoverAsync(admin, $"{BackendUrl}/api/organizations/{id}");
        }
    }

    [Test]
    public async Task User_IsCreatedFromTheUsersPageThenDeletedFromItsDetailPage()
    {
        var username = NewUsername();
        var email = $"{username}@example.com";

        await NavigateToAsync("users");
        await Page.Locator("main").GetByRole(AriaRole.Button, new() { Name = "Create", Exact = true }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex(@"/users/new$"));

        await Page.FillAsync("#user-create-username", username);
        await Page.FillAsync("#user-create-email", email);
        await Page.Locator("main").GetByRole(AriaRole.Button, new() { Name = "Create", Exact = true }).ClickAsync();

        // With no mail sender configured the page stays on the outcome of the creation and offers to open the new
        // account; with one, it goes to the account itself.
        await Page.WaitForFunctionAsync(
            "() => !!document.querySelector('.user-create-result') || /\\/users\\/\\d+$/.test(location.pathname)",
            null, new() { Timeout = 15000 });
        var outcome = Page.Locator(".user-create-result");
        if (await outcome.IsVisibleAsync())
        {
            await Expect(outcome).ToContainTextAsync(username);
            await outcome.GetByRole(AriaRole.Button, new() { Name = "Open the user" }).ClickAsync();
        }

        await Expect(Page).ToHaveURLAsync(new Regex(@"/users/\d+$"));
        var userId = IdFromUrl(Page.Url, "users");
        await Expect(Page.Locator("#oe-pages-users-useredit-4")).ToHaveValueAsync(username);
        await Expect(Page.Locator("#oe-pages-users-useredit-5")).ToHaveValueAsync(email);

        // The new account is in the list, active and without any role.
        await NavigateToAsync("users");
        await SetGridFilterAsync("users", "Username", username);
        var row = GridRow(username);
        await Expect(row).ToBeVisibleAsync();
        await Expect(row).ToContainTextAsync(email);
        await Expect(row.Locator(".lyra-badge")).ToHaveCountAsync(0);

        // Deleting it from its page asks for a confirmation, then leaves the page for the list.
        await NavigateToAsync($"users/{userId}");
        await Expect(Page.Locator("#oe-pages-users-useredit-4")).ToHaveValueAsync(username);
        await Page.Locator("main").GetByRole(AriaRole.Button, new() { Name = "Delete", Exact = true }).ClickAsync();
        var dialog = Page.Locator(".lyra-dialog");
        await Expect(dialog).ToBeVisibleAsync();
        await Expect(dialog).ToContainTextAsync("Are you sure you want to delete this user?");
        var confirm = dialog.GetByRole(AriaRole.Button, new() { Name = "Delete", Exact = true });
        await Expect(confirm).ToBeEnabledAsync(new() { Timeout = 15000 });
        await confirm.ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex(@"/users$"));

        await NavigateToAsync("users");
        await SetGridFilterAsync("users", "Username", username);
        await Expect(GridRow(username)).ToHaveCountAsync(0);
        await SetGridFilterAsync("users", "Username", string.Empty);

        using var admin = await CreateAdminClientAsync();
        var read = await admin.GetAsync($"{BackendUrl}/api/users/{userId}");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "The deleted account must be gone from the API too.");
    }

    [Test]
    public async Task AdminRole_IsGrantedThenRemovedFromAUserAndShownInTheList()
    {
        var username = NewUsername();
        int userId;
        using (var admin = await CreateAdminClientAsync())
        {
            var create = await admin.PostAsJsonAsync($"{BackendUrl}/api/users",
                new { Username = username, Email = $"{username}@example.com", Roles = Array.Empty<string>() });
            create.EnsureSuccessStatusCode();
            userId = (await create.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        }

        var adminRole = Page.GetByRole(AriaRole.Checkbox, new() { Name = "Admin", Exact = true });
        var selectedRoles = Page.Locator(".role-assignment-count");

        // Grant: the role is ticked and counted on the Roles tab, then listed as a badge on the user's row.
        await NavigateToAsync($"users/{userId}?tab=roles");
        await Expect(adminRole).ToBeVisibleAsync();
        await Expect(adminRole).Not.ToBeCheckedAsync();
        await Expect(selectedRoles).ToHaveTextAsync("0 selected");
        await adminRole.CheckAsync();
        await Expect(adminRole).ToBeCheckedAsync();
        await Expect(selectedRoles).ToHaveTextAsync("1 selected");
        await Expect(Page.Locator(".lyra-notification--success").Filter(new() { HasText = "User saved." })).ToBeVisibleAsync();

        await NavigateToAsync("users");
        await SetGridFilterAsync("users", "Username", username);
        var row = GridRow(username);
        await Expect(row).ToBeVisibleAsync();
        await Expect(row.Locator(".lyra-badge").Filter(new() { HasText = "Admin" })).ToBeVisibleAsync();

        // The grant survives a reload of the user's page.
        await NavigateToAsync($"users/{userId}?tab=roles");
        await Expect(adminRole).ToBeCheckedAsync();
        await Expect(selectedRoles).ToHaveTextAsync("1 selected");

        // Remove: the role is unticked, the count drops, and the badge leaves the user's row.
        await adminRole.UncheckAsync();
        await Expect(adminRole).Not.ToBeCheckedAsync();
        await Expect(selectedRoles).ToHaveTextAsync("0 selected");
        // The page unticks the box and drops the count at once, then saves: the picker stays disabled until the save
        // has ended. Leaving earlier makes the navigation abort the PUT and the role is never removed.
        await Expect(adminRole).ToBeEnabledAsync(new() { Timeout = 15000 });

        await NavigateToAsync("users");
        await SetGridFilterAsync("users", "Username", username);
        await Expect(row).ToBeVisibleAsync();
        await Expect(row.Locator(".lyra-badge").Filter(new() { HasText = "Admin" })).ToHaveCountAsync(0);
        await SetGridFilterAsync("users", "Username", string.Empty);

        await NavigateToAsync($"users/{userId}?tab=roles");
        await Expect(adminRole).Not.ToBeCheckedAsync();
        await Expect(selectedRoles).ToHaveTextAsync("0 selected");

        using var check = await CreateAdminClientAsync();
        var user = await check.GetFromJsonAsync<JsonElement>($"{BackendUrl}/api/users/{userId}");
        Assert.That(user.GetProperty("roles").EnumerateArray().Select(role => role.GetString()), Does.Not.Contain("Admin"),
            "The API must agree that the Admin role was removed.");
    }

    [Test]
    public async Task Organization_IsCreatedFromTheOrganizationsPageThenDeletedFromItsRow()
    {
        var suffix = NewSuffix();
        var name = $"{OwnPrefix}org-{suffix}";
        _organizationNames.Add(name);

        await NavigateToAsync("admin/organizations");
        await Page.Locator("main").GetByRole(AriaRole.Button, new() { Name = "Create", Exact = true }).ClickAsync();
        var dialog = Page.Locator(".lyra-dialog");
        await Expect(dialog).ToBeVisibleAsync();
        await dialog.Locator("#oe-pages-organizations-organizationdialog-1").FillAsync(name);
        await dialog.Locator("#oe-pages-organizations-organizationdialog-2").FillAsync(name);
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true }).ClickAsync();

        // Creating leads straight to the new organization's page.
        await Expect(Page).ToHaveURLAsync(new Regex(@"/admin/organizations/\d+$"));
        var organizationId = IdFromUrl(Page.Url, "organizations");
        await Expect(Page.Locator("#oe-pages-organizations-organizationdetail-1")).ToHaveValueAsync(name);
        await Expect(Page.Locator("#oe-pages-organizations-organizationdetail-2")).ToHaveValueAsync(name);

        await NavigateToAsync("admin/organizations");
        await SetGridFilterAsync("admin/organizations", "Name", name);
        var row = GridRow(name);
        await Expect(row).ToBeVisibleAsync();
        await Expect(row.Locator(".lyra-badge").Filter(new() { HasText = name })).ToBeVisibleAsync();

        // Deleting it from its row asks for a confirmation naming it, then the row goes.
        await row.GetByRole(AriaRole.Button, new() { Name = "Delete", Exact = true }).ClickAsync();
        var confirmation = Page.Locator(".lyra-dialog");
        await Expect(confirmation).ToContainTextAsync($"Are you sure you want to delete the organization '{name}'?");
        await confirmation.Locator(".lyra-confirm__action").ClickAsync();
        await Expect(GridRow(name)).ToHaveCountAsync(0);

        await NavigateToAsync("admin/organizations");
        await SetGridFilterAsync("admin/organizations", "Name", name);
        await Expect(GridRow(name)).ToHaveCountAsync(0);
        await SetGridFilterAsync("admin/organizations", "Name", string.Empty);

        using var admin = await CreateAdminClientAsync();
        var read = await admin.GetAsync($"{BackendUrl}/api/organizations/{organizationId}");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "The deleted organization must be gone from the API too.");
    }

    private string NewUsername()
    {
        var username = $"{OwnPrefix}user-{NewSuffix()}";
        _usernames.Add(username);
        return username;
    }

    /// <summary>The row of the grid on screen that shows <paramref name="text"/> (the grids also render spacer rows).</summary>
    private ILocator GridRow(string text) =>
        Page.Locator(".lyra-data-grid tbody tr").Filter(new() { HasText = text });

    /// <summary>Types <paramref name="value"/> in the header filter of <paramref name="column"/> (an empty one clears it) and
    /// closes the filter's panel, which would otherwise cover the first row.</summary>
    private async Task SetGridFilterAsync(string path, string column, string value)
    {
        var header = Page.Locator($"th[data-lyra-col='{column}']");
        var panel = header.Locator(".lyra-data-grid__filter-menu-panel");
        if (!await panel.IsVisibleAsync())
            await header.Locator("summary").ClickAsync();
        var input = panel.Locator("input.lyra-data-grid__filter");
        await Expect(input).ToBeVisibleAsync();
        await input.FillAsync(value);
        await Page.Locator("h1").First.ClickAsync();
        await Expect(panel).ToBeHiddenAsync();
        await WaitForNoSpinnerAsync();

        _filteredGrids.RemoveAll(item => item.Path == path && item.Column == column);
        if (value.Length > 0)
            _filteredGrids.Add((path, column));
    }

    private static int IdFromUrl(string url, string segment) =>
        int.Parse(Regex.Match(url, $@"/{segment}/(\d+)").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<List<int>> FindIdsAsync(HttpClient admin, string resource, string nameProperty, string name)
    {
        Assert.That(name, Does.StartWith(OwnPrefix), "Only what this fixture created is ever removed.");
        var page = await admin.GetFromJsonAsync<JsonElement>(
            $"{BackendUrl}/api/{resource}?page=1&pageSize=50&search={Uri.EscapeDataString(name)}");
        return page.GetProperty("items").EnumerateArray()
            .Where(item => item.GetProperty(nameProperty).GetString() == name)
            .Select(item => item.GetProperty("id").GetInt32())
            .ToList();
    }

    private static async Task DeleteLeftoverAsync(HttpClient admin, string url)
    {
        var response = await admin.DeleteAsync(url);
        if (response.StatusCode != HttpStatusCode.NotFound)
            response.EnsureSuccessStatusCode();
    }
}
