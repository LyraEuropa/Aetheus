// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Servers;
using Bunit;
using LyraEuropa.Blazor.Components;
using Microsoft.Extensions.DependencyInjection;
using ServersPage = Aetheus.Front.Components.Servers.Servers;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>Retired servers have a separate list where permanent deletion requires
/// server-administrator permission.</summary>
public sealed class RetiredServersDialogTests : BunitContext
{
    private BunitTestHelper.TestHandler _handler = null!;

    private static PaginatedResult<RetiredServerDto> OneRetired() => new()
    {
        Items =
        [
            new RetiredServerDto
            {
                Id = 4,
                Name = "build-host-01.example",
                Hostname = "build-host-01.example",
                RetiredAt = new DateTime(2026, 9, 14, 8, 0, 0, DateTimeKind.Local),
                HasMachineIdentity = true
            }
        ],
        TotalCount = 1
    };

    private IRenderedComponent<RetiredServersDialog> RenderDialog(bool isAdmin)
    {
        _handler = BunitTestHelper.RegisterServices(this, isAdmin: isAdmin);
        _handler.SetJsonResponse(HttpMethod.Get, "api/servers/retired", OneRetired());
        var cut = Render<RetiredServersDialog>();
        cut.WaitForAssertion(() => Assert.Contains("build-host-01.example", cut.Markup, StringComparison.Ordinal));
        return cut;
    }

    [Fact]
    public void ListsRetiredServers_WithTheHintThatAReinstallRestoresThem()
    {
        var cut = RenderDialog(isAdmin: true);

        Assert.Contains("RetiredServersHint", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("MachineIdentityKnown", cut.Markup, StringComparison.Ordinal);
        Assert.Contains(_handler.Requests, request => request.Method == "GET" && request.Url.Contains("api/servers/retired", StringComparison.Ordinal));
    }

    [Fact]
    public void PermanentDeletion_IsOfferedToAServerAdminOnly()
    {
        var admin = RenderDialog(isAdmin: true);
        Assert.Single(admin.FindAll("button[aria-label='PurgeServer']"));
    }

    [Fact]
    public void PermanentDeletion_IsNotOfferedWithoutServerAdmin()
    {
        var reader = RenderDialog(isAdmin: false);
        Assert.Empty(reader.FindAll("button[aria-label='PurgeServer']"));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void ORG25_3_MovingToAnotherOrganization_IsOfferedToASiteAdministratorOnly(bool isAdmin, int menus)
    {
        var cut = RenderDialog(isAdmin);

        Assert.Equal(menus, cut.FindAll(".lyra-overflow-menu__trigger").Count);
        if (menus == 0) return;
        cut.Find(".lyra-overflow-menu__trigger").Click();
        Assert.Contains(cut.FindAll(".lyra-menu__item"), item => item.TextContent.Contains("MoveServer", StringComparison.Ordinal));
    }

    [Fact]
    public void ORG25_3_WhatAMovedServerLeft_IsMarked_AndCannotBeMoved()
    {
        _handler = BunitTestHelper.RegisterServices(this, isAdmin: true);
        _handler.SetJsonResponse(HttpMethod.Get, "api/servers/retired",
            new PaginatedResult<RetiredServerDto> { Items = [OneRetired().Items[0] with { MovedAway = true }], TotalCount = 1 });
        var cut = Render<RetiredServersDialog>();

        cut.WaitForAssertion(() => Assert.Contains("ServerMovedAwayHint", cut.Markup, StringComparison.Ordinal));
        Assert.Empty(cut.FindAll(".lyra-overflow-menu__trigger"));
        Assert.Single(cut.FindAll("button[aria-label='PurgeServer']"));
    }

    /// <summary>The organization a server left only reads what it left: no deletion is offered, whatever its right on servers.</summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public void ORG25_3_WhatAMovedServerLeft_IsNotDeletedByItsFormerOrganization(bool movedAway, int buttons)
    {
        _handler = BunitTestHelper.RegisterServices(this, isAdmin: false);
        Services.GetRequiredService<PermissionService>().SetPermissions(
            [new EffectivePermissionDto { ResourceType = ResourceType.Server, ResourceId = null, Permission = Permission.Admin }], isAdmin: false);
        _handler.SetJsonResponse(HttpMethod.Get, "api/servers/retired",
            new PaginatedResult<RetiredServerDto> { Items = [OneRetired().Items[0] with { MovedAway = movedAway }], TotalCount = 1 });
        var cut = Render<RetiredServersDialog>();

        cut.WaitForAssertion(() => Assert.Contains("build-host-01.example", cut.Markup, StringComparison.Ordinal));
        Assert.Equal(buttons, cut.FindAll("button[aria-label='PurgeServer']").Count);
    }

    [Fact]
    public async Task ConfirmedPurge_CallsThePermanentEndpoint_AndDropsTheRow()
    {
        var cut = RenderDialog(isAdmin: true);
        _handler.SetResponse(HttpMethod.Delete, "api/servers/4/permanent", System.Net.HttpStatusCode.NoContent);
        _handler.SetJsonResponse(HttpMethod.Get, "api/servers/retired", new PaginatedResult<RetiredServerDto>());

        await cut.InvokeAsync(() => cut.Instance.PurgeServerConfirmedAsync(OneRetired().Items[0]));

        Assert.Contains(_handler.Requests, request => request.Method == "DELETE" && request.Url.EndsWith("api/servers/4/permanent", StringComparison.Ordinal));
        cut.WaitForAssertion(() => Assert.Equal(0, cut.FindComponent<AetheusDataGrid<RetiredServerDto>>().Instance.Count));
        var notification = Assert.Single(Services.Toasts());
        Assert.Equal(LyraSeverity.Success, notification.Severity);
    }

    [Fact]
    public async Task APurgedServer_LeavesTheGridBeforeTheListIsReadAgain_AndTheReadDrawsNoBar()
    {
        var cut = RenderDialog(isAdmin: true);
        _handler.SetResponse(HttpMethod.Delete, "api/servers/4/permanent", System.Net.HttpStatusCode.NoContent);
        var gate = new TaskCompletionSource<PaginatedResult<RetiredServerDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.SetAsyncJsonResponse(HttpMethod.Get, "api/servers/retired", _ => gate.Task);
        var grid = cut.FindComponent<AetheusDataGrid<RetiredServerDto>>().Instance;

        await cut.InvokeAsync(() => cut.Instance.PurgeServerConfirmedAsync(OneRetired().Items[0]));

        cut.WaitForAssertion(() => Assert.DoesNotContain("build-host-01.example", cut.Markup, StringComparison.Ordinal));
        Assert.False(grid.BackgroundRefresh.IsCompleted);
        Assert.Empty(cut.FindAll("thead > tr.lyra-data-grid__progress .lyra-loading-bar"));

        gate.SetResult(new PaginatedResult<RetiredServerDto>());
        await cut.InvokeAsync(() => grid.BackgroundRefresh);
        Assert.DoesNotContain("build-host-01.example", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefusedPurge_KeepsTheRow_AndSaysSo()
    {
        var cut = RenderDialog(isAdmin: true);
        _handler.SetResponse(HttpMethod.Delete, "api/servers/4/permanent", System.Net.HttpStatusCode.Conflict);

        await cut.InvokeAsync(() => cut.Instance.PurgeServerConfirmedAsync(OneRetired().Items[0]));

        cut.WaitForAssertion(() => Assert.Contains("build-host-01.example", cut.Markup, StringComparison.Ordinal));
        var notification = Assert.Single(Services.Toasts());
        Assert.Equal(LyraSeverity.Danger, notification.Severity);
    }

    [Fact]
    public void ServersPage_OffersTheRetiredServersList_AndRetiresInsteadOfDeleting()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        _handler.SetJsonResponse(HttpMethod.Get, "api/servers", new PaginatedResult<ServerDto>
        {
            Items = [new ServerDto { Id = 5, Name = "vps-other", Hostname = "vps-other" }],
            TotalCount = 1
        });
        var cut = Render<ServersPage>();
        cut.WaitForAssertion(() => Assert.Contains("vps-other", cut.Markup, StringComparison.Ordinal));
        var opened = new List<string>();
        Services.GetRequiredService<LyraDialogService>().OnOpen += (title, _, _, _) => opened.Add(title ?? string.Empty);

        cut.Find(".lyra-overflow-menu__trigger").Click();
        cut.FindAll(".lyra-menu__item").Single(item => item.TextContent.Contains("RetiredServers", StringComparison.Ordinal)).Click();

        Assert.Equal(["RetiredServers"], opened);
        // STD-BTN detection 11: retiring a server is an entry of the row's "More actions" menu.
        Assert.NotNull(cut.FindMenuItem("RetireServer"));
    }
}
