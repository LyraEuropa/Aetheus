// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Servers.ServerDetailSections;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OmniEurope.Blazor.Components;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>User decision 2026-12-11: declaring a server a development workstation is confirmed first, withdrawing it
/// is not, and the page shows the declaration the server answered.</summary>
public sealed class ServerOverviewDevelopmentWorkstationTests : BunitContext
{
    private const string WorkstationUrl = "api/servers/1/development-workstation";
    private readonly BunitTestHelper.TestHandler _handler;

    public ServerOverviewDevelopmentWorkstationTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        BunitTestHelper.UseImmediateDialogs(this);
        Services.GetRequiredService<PermissionService>().SetPermissions([], isAdmin: true);
        // The development workstation tile sits in the runner tab, beside the container isolation one.
        ServerOverviewTabsTests.OpenTab(this, "runner");
    }

    private ImmediateDialogService Dialog => (ImmediateDialogService)Services.GetRequiredService<OmniDialogService>();
    private OmniOverlayService Toasts => Services.GetRequiredService<OmniOverlayService>();

    private IRenderedComponent<ServerOverviewSection> RenderSection(bool declared, Action<ServerDetailDto>? changed = null) =>
        Render<ServerOverviewSection>(p => p
            .Add(x => x.Server, new ServerDetailDto
            {
                Id = 1,
                Name = "DESKTOP-DEV",
                Hostname = "desktop-dev",
                Type = ServerType.Normal,
                Status = ServerStatus.Online,
                Tags = [],
                Services = [],
                DockerAvailable = true,
                DevelopmentWorkstation = declared,
            })
            .Add(x => x.MetricsReceived, true)
            .Add(x => x.ServerChanged, server => changed?.Invoke(server)));

    private static Task ClickAsync(IRenderedComponent<ServerOverviewSection> cut, string label) =>
        cut.FindAll("button").Single(button => button.TextContent.Trim() == label).ClickAsync(new());

    [Fact]
    public async Task DeclaringDeclined_ChangesNothing()
    {
        Dialog.ConfirmResult = false;
        var cut = RenderSection(declared: false);

        await ClickAsync(cut, "DevelopmentWorkstationDeclare");

        // The test localizer returns the key: the confirmation shown is the declaration's own.
        Assert.Equal("DevelopmentWorkstationConfirmBody", Dialog.LastConfirmMessage);
        Assert.DoesNotContain(_handler.Requests, request => request.Url.Contains(WorkstationUrl, StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeclaringConfirmed_ShowsTheAnsweredDeclaration()
    {
        Dialog.ConfirmResult = true;
        _handler.SetJsonResponse(WorkstationUrl, new ServerDto { Id = 1, DevelopmentWorkstation = true });
        ServerDetailDto? changed = null;
        var cut = RenderSection(declared: false, server => changed = server);

        await ClickAsync(cut, "DevelopmentWorkstationDeclare");

        Assert.True(changed?.DevelopmentWorkstation);
        Assert.Contains(_handler.RequestDetails, request => request.Url.Contains(WorkstationUrl, StringComparison.Ordinal)
            && request.Body!.Contains("true", StringComparison.Ordinal));
        Assert.Contains("DevelopmentWorkstationWithdraw", cut.Markup, StringComparison.Ordinal);
        Assert.Equal(OmniSeverity.Success, Assert.Single(Toasts.Toasts()).Severity);
    }

    [Fact]
    public async Task Withdrawing_IsNotConfirmed()
    {
        _handler.SetJsonResponse(WorkstationUrl, new ServerDto { Id = 1, DevelopmentWorkstation = false });
        var cut = RenderSection(declared: true);

        await ClickAsync(cut, "DevelopmentWorkstationWithdraw");

        Assert.Null(Dialog.LastConfirmMessage);
        Assert.Contains(_handler.RequestDetails, request => request.Url.Contains(WorkstationUrl, StringComparison.Ordinal)
            && request.Body!.Contains("false", StringComparison.Ordinal));
        Assert.Equal(OmniSeverity.Success, Assert.Single(Toasts.Toasts()).Severity);
    }

    [Fact]
    public async Task ARefusedChange_IsReportedAndKeepsTheDeclaration()
    {
        _handler.SetResponse(WorkstationUrl, System.Net.HttpStatusCode.Forbidden);
        var cut = RenderSection(declared: true);

        await ClickAsync(cut, "DevelopmentWorkstationWithdraw");

        Assert.Equal(OmniSeverity.Danger, Assert.Single(Toasts.Toasts()).Severity);
        Assert.Contains("DevelopmentWorkstationWithdraw", cut.Markup, StringComparison.Ordinal);
    }
}
