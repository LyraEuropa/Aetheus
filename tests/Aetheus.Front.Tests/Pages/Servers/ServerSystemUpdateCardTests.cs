// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http;
using Aetheus.Front.Components.Servers.ServerDetailSections;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>R15-8: "Mettre à jour le serveur" asks first, then orders the O-36 update through its own endpoint and follows
/// the task; it is disabled, with the reason said, without the system upgrade permission (server.system.upgrade, the one the
/// endpoint checks: Server Write alone is not enough), without the agent's grant, or offline.</summary>
public sealed class ServerSystemUpdateCardTests : BunitContext
{
    private const string Endpoint = "api/servers/1/system-update";

    private static ServerDetailDto Server(bool granted = true, ServerStatus status = ServerStatus.Online) => new()
    {
        Id = 1,
        Name = "vps-1",
        Status = status,
        OsDescription = "Ubuntu 24.04.1 LTS",
        AgentCapabilities = granted ? [AgentCapabilities.HostReboot, AgentCapabilities.HostSystemUpdate] : [AgentCapabilities.HostReboot]
    };

    private (IRenderedComponent<ServerSystemUpdateCard> Cut, BunitTestHelper.TestHandler Handler, ImmediateDialogService Dialog) RenderCard(
        ServerDetailDto server, bool authenticated = true, bool? confirm = true, bool holdsUpgrade = true)
    {
        // Read and Write everywhere, the Contributor's keys, plus (by default) the system upgrade permission.
        var handler = BunitTestHelper.RegisterServices(this, authenticated,
            extraPermissionKeys: holdsUpgrade ? [PermissionKeys.ServerSystemUpgrade] : null);
        BunitTestHelper.UseImmediateDialogs(this);
        var dialog = (ImmediateDialogService)Services.GetRequiredService<LyraDialogService>();
        dialog.ConfirmResult = confirm;
        handler.SetJsonResponse(HttpMethod.Post, Endpoint, new ServerSystemUpdateOrderedDto { TaskId = 42 });
        return (Render<ServerSystemUpdateCard>(p => p.Add(x => x.Server, server)), handler, dialog);
    }

    private static int Posts(BunitTestHelper.TestHandler handler) =>
        handler.RequestsSnapshot().Count(r => r.Method == "POST" && r.Url.Contains(Endpoint, StringComparison.Ordinal));

    [Fact]
    public void Confirmed_OrdersTheUpdate_OnceThroughItsEndpoint()
    {
        var (cut, handler, dialog) = RenderCard(Server());

        cut.Find(".server-system-update-button").Click();

        cut.WaitForAssertion(() => Assert.Equal(1, Posts(handler)));
        Assert.Equal("ServerSystemUpdateTitle", dialog.LastTitle);
        Assert.Equal("ServerSystemUpdateConfirmVerb", dialog.LastConfirmOptions!.OkButtonText);
        Assert.False(dialog.LastConfirmOptions.Destructive);
        Assert.Empty(cut.FindAll(".server-system-update-disabled"));
    }

    [Fact]
    public void Dismissed_SendsNothing()
    {
        var (cut, handler, dialog) = RenderCard(Server(), confirm: false);

        cut.Find(".server-system-update-button").Click();

        Assert.Equal(1, dialog.OpenCount);
        Assert.Equal(0, Posts(handler));
    }

    [Fact]
    public void WithoutTheAgentsGrant_TheButtonIsDisabled_WithTheReason()
    {
        var (cut, handler, dialog) = RenderCard(Server(granted: false));

        Assert.True(cut.Find(".server-system-update-button").HasAttribute("disabled"));
        Assert.Contains("ServerSystemUpdateNotGranted", cut.Find(".server-system-update-disabled").TextContent, StringComparison.Ordinal);
        cut.Find(".server-system-update-button").Click();
        Assert.Equal(0, dialog.OpenCount);
        Assert.Equal(0, Posts(handler));
        Assert.Equal("/servers/add-agent", cut.Find(".server-system-update-wizard-link").GetAttribute("href"));
    }

    [Fact]
    public void WithTheAgentsGrant_NoLinkToTheAddAgentWizardIsShown()
    {
        var (cut, _, _) = RenderCard(Server());

        Assert.Empty(cut.FindAll(".server-system-update-wizard-link"));
    }

    [Fact]
    public void WithoutTheAgentsGrant_AnUpgraderWithoutServerWrite_SeesTheReason_ButNoLinkToTheAddAgentWizard()
    {
        var (cut, _, _) = RenderCard(Server(granted: false));
        var permissions = Services.GetRequiredService<PermissionService>();

        permissions.SetPermissions(
            [new EffectivePermissionDto { ResourceType = ResourceType.Server, ResourceId = 1, Permission = Permission.Read }],
            isAdmin: false,
            [new EffectivePermissionKeyDto(PermissionKeys.ServerSystemUpgrade, 1, null)]);
        Assert.True(permissions.Can(PermissionKeys.ServerSystemUpgrade, 1)); // Only Server Write is missing.
        Assert.False(permissions.CanWrite(ResourceType.Server));
        cut.Render();

        Assert.Contains("ServerSystemUpdateNotGranted", cut.Find(".server-system-update-disabled").TextContent, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll(".server-system-update-wizard-link"));
    }

    [Fact]
    public void AnOfflineAgent_DisablesTheButton_WithTheReason()
    {
        var (cut, _, _) = RenderCard(Server(status: ServerStatus.Offline));

        Assert.True(cut.Find(".server-system-update-button").HasAttribute("disabled"));
        Assert.Contains("ServerSystemUpdateAgentOffline", cut.Find(".server-system-update-disabled").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutAnyRight_TheButtonIsDisabled_WithTheReason()
    {
        var (cut, handler, _) = RenderCard(Server(), authenticated: false);

        Assert.True(cut.Find(".server-system-update-button").HasAttribute("disabled"));
        Assert.Contains("ServerSystemUpdateNoRight", cut.Find(".server-system-update-disabled").TextContent, StringComparison.Ordinal);
        Assert.Equal(0, Posts(handler));
    }

    [Fact]
    public void AWriterWithoutTheSystemUpgradePermission_SeesTheButtonDisabled_WithTheReason_AndCannotOrder()
    {
        var (cut, handler, dialog) = RenderCard(Server(), holdsUpgrade: false);
        var permissions = Services.GetRequiredService<PermissionService>();
        Assert.True(permissions.CanWrite(ResourceType.Server, 1)); // Server Write is held: the key is what is missing.

        Assert.True(cut.Find(".server-system-update-button").HasAttribute("disabled"));
        Assert.Contains("ServerSystemUpdateNoRight", cut.Find(".server-system-update-disabled").TextContent, StringComparison.Ordinal);
        cut.Find(".server-system-update-button").Click();
        Assert.Equal(0, dialog.OpenCount);
        Assert.Equal(0, Posts(handler));
    }

    [Fact]
    public void TheSystemUpgradePermissionHeldOnThisServerOnly_EnablesTheButton()
    {
        var (cut, _, _) = RenderCard(Server(), holdsUpgrade: false);
        var permissions = Services.GetRequiredService<PermissionService>();

        permissions.SetPermissions(
            [new EffectivePermissionDto { ResourceType = ResourceType.Server, ResourceId = 1, Permission = Permission.Read }],
            isAdmin: false,
            [new EffectivePermissionKeyDto(PermissionKeys.ServerSystemUpgrade, 1, null)]);
        Assert.False(permissions.CanWrite(ResourceType.Server, 1));
        cut.Render();

        Assert.False(cut.Find(".server-system-update-button").HasAttribute("disabled"));
        Assert.Empty(cut.FindAll(".server-system-update-disabled"));
    }

    [Fact]
    public void ARefusal_IsSentOnce_AndTheButtonIsFreeAgain()
    {
        var (cut, handler, _) = RenderCard(Server());
        handler.SetRawResponse(HttpMethod.Post, Endpoint,
            $"{{\"message\":\"Server 1 is busy: Build - web.\",\"code\":\"{ServerSystemUpdateErrorCodes.ServerBusy}\"}}",
            "application/json", HttpStatusCode.Conflict);

        cut.Find(".server-system-update-button").Click();

        cut.WaitForAssertion(() => Assert.Equal(1, Posts(handler)));
        // The button is usable again (nothing left waiting for a task that was never queued).
        cut.WaitForAssertion(() => Assert.False(cut.Find(".server-system-update-button").HasAttribute("disabled")));
    }

    [Theory]
    [InlineData(ServerSystemUpdateErrorCodes.WindowsServer, "ServerSystemUpdateWindowsUnsupported")]
    [InlineData(ServerSystemUpdateErrorCodes.NotGranted, "ServerSystemUpdateNotGranted")]
    [InlineData(ServerSystemUpdateErrorCodes.ServerBusy, "ServerSystemUpdateServerBusy")]
    [InlineData(ServerSystemUpdateErrorCodes.PackagesBusy, "ServerSystemUpdatePackagesBusy")]
    public void EveryRefusalCode_IsSaidInTheReadersLanguage(string code, string key) =>
        Assert.Equal(key, ApiErrorCodeText.Describe(code, new BunitTestHelper.StubLocalizer()));
}
