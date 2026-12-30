// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Servers.Sections;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>
/// R-101: on the overview page of a server, declaring it a development workstation stays shown in the tab that
/// saved it. The page reads the server from the loader the layout cascades and re-renders on every heartbeat:
/// a change the section kept to itself was handed back the loader's old value at the next render.
/// </summary>
public sealed class ServerOverviewLiveSettingsTests : BunitContext
{
    private const string WorkstationUrl = "api/servers/1/development-workstation";
    private readonly BunitTestHelper.TestHandler _handler;

    public ServerOverviewLiveSettingsTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        this.UseInMemoryHubs();
        BunitTestHelper.UseImmediateDialogs(this);
        Services.GetRequiredService<PermissionService>().SetPermissions([], isAdmin: true);
        ServerOverviewTabsTests.OpenTab(this, "runner");
        _handler.SetJsonResponse("api/servers/1", new ServerDetailDto
        {
            Id = 1,
            Name = "DESKTOP-DEV",
            Hostname = "desktop-dev",
            Type = ServerType.Normal,
            Status = ServerStatus.Online,
            DockerAvailable = true
        });
        _handler.SetJsonResponse("api/monitoring/servers/1/metrics", new List<ServerMetricDto>());
    }

    private ImmediateDialogService Dialog => (ImmediateDialogService)Services.GetRequiredService<LyraDialogService>();

    private async Task<ServerDetailLoader> LoaderAsync()
    {
        var loader = new ServerDetailLoader(
            Services.GetRequiredService<ApiClient>(),
            Services.GetRequiredService<HubConnectionFactory>(),
            Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>(),
            NullLogger<ServerDetailLoader>.Instance);
        await loader.EnsureLoadedAsync(1, Xunit.TestContext.Current.CancellationToken);
        return loader;
    }

    [Fact]
    public async Task DeclaringAWorkstation_StaysShownAfterTheNextRenderOfThePage()
    {
        await using var loader = await LoaderAsync();
        Dialog.ConfirmResult = true;
        _handler.SetJsonResponse(WorkstationUrl, new ServerDto { Id = 1, Name = "DESKTOP-DEV", DevelopmentWorkstation = true });
        var cut = Render<Overview>(p => p
            .Add(x => x.Id, 1)
            .AddCascadingValue("ServerLoader", loader));

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "DevelopmentWorkstationDeclare").ClickAsync(new());
        // The layout re-renders the page on every loader change (a heartbeat): the page reads the loader again.
        cut.Render();

        Assert.True(loader.Server?.DevelopmentWorkstation);
        Assert.Contains(cut.FindAll("button"), b => b.TextContent.Trim() == "DevelopmentWorkstationWithdraw");
        Assert.Contains("DevelopmentWorkstationDeclared", cut.Markup, StringComparison.Ordinal);
    }
}
