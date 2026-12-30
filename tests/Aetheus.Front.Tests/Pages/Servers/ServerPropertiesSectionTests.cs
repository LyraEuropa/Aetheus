// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Servers.ServerDetailSections;
using Aetheus.Front.Components.Shared;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Servers;

public class ServerPropertiesSectionTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public ServerPropertiesSectionTests()
    {
        // The section also holds the reboot schedule card (recette R-8), which reads the schedule: none here.
        _handler = BunitTestHelper.RegisterServices(this);
        _handler.SetResponse(HttpMethod.Get, "reboot-schedule", System.Net.HttpStatusCode.NoContent);
    }

    private static ServerDetailDto Vps(string name = "vps-1", params string[] tags) =>
        new() { Id = 7, Name = name, Hostname = "vps-1", Status = ServerStatus.Online, Type = ServerType.Normal, Tags = [.. tags] };

    // D21-32: what the header's Configuration panel allowed, now on this page.
    [Fact]
    public async Task ACallerWhoMayWrite_ChangesTheNameTypeAndTags_AndTheRestOfThePageFollows()
    {
        var loader = Services.GetRequiredService<ServerDetailLoader>();
        typeof(ServerDetailLoader).GetProperty(nameof(ServerDetailLoader.Server))!.SetValue(loader, Vps(tags: "old"));
        _handler.SetJsonResponse(HttpMethod.Put, "api/servers/7", new ServerDto { Id = 7, Name = "vps-paris", Type = ServerType.Docker, Tags = ["web", "prod"] });
        var cut = Render<CascadingValue<ServerDetailLoader>>(p => p
            .Add(c => c.Value, loader).Add(c => c.Name, "ServerLoader")
            .AddChildContent<ServerPropertiesSection>(section => section.Add(x => x.Server, loader.Server!)));
        Assert.Equal("old", cut.Find("#server-edit-tags").GetAttribute("value"));

        cut.Find("#server-edit-name").Input("vps-paris");
        cut.Find("#server-edit-tags").Input("web, prod");
        await cut.Find("[data-testid='server-identity-save']").ClickAsync(new());

        var sent = Assert.Single(_handler.RequestDetails, request => request.Method == "PUT");
        Assert.Contains("\"name\":\"vps-paris\"", sent.Body, StringComparison.Ordinal);
        Assert.Contains("\"tags\":[\"web\",\"prod\"]", sent.Body, StringComparison.Ordinal);
        Assert.Equal("vps-paris", loader.Server!.Name);
        Assert.Equal(ServerType.Docker, loader.Server.Type);
    }

    [Fact]
    public void AFailedSave_KeepsWhatWasTyped_AndSaysSo()
    {
        _handler.SetResponse(HttpMethod.Put, "api/servers/7", System.Net.HttpStatusCode.BadRequest);
        var cut = Render<ServerPropertiesSection>(p => p.Add(x => x.Server, Vps()));
        cut.Find("#server-edit-name").Input("typed");

        cut.Find("[data-testid='server-identity-save']").Click();

        cut.WaitForAssertion(() => Assert.Equal("typed", cut.Find("#server-edit-name").GetAttribute("value")));
    }

    [Fact]
    public void ALiveUpdate_FollowsTheServer_ButNeverOverwritesWhatIsBeingTyped()
    {
        var cut = Render<ServerPropertiesSection>(p => p.Add(x => x.Server, Vps()));
        cut.Render(p => p.Add(x => x.Server, Vps("renamed")));
        Assert.Equal("renamed", cut.Find("#server-edit-name").GetAttribute("value"));

        cut.Find("#server-edit-name").Input("typed");
        cut.Render(p => p.Add(x => x.Server, Vps("renamed", "live")));
        Assert.Equal("typed", cut.Find("#server-edit-name").GetAttribute("value"));
    }

    [Fact]
    public void ACallerWhoMayOnlyRead_SeesThem_WithoutTheForm()
    {
        Services.GetRequiredService<PermissionService>().SetPermissions([], isAdmin: false);

        var cut = Render<ServerPropertiesSection>(p => p.Add(x => x.Server, Vps(tags: "web")));

        Assert.Empty(cut.FindAll("#server-edit-name"));
        Assert.Contains("web", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void Renders_PropertiesSection_ShowsServerFields()
    {
        var server = new ServerDetailDto
        {
            Id = 1,
            Name = "web-01",
            Status = ServerStatus.Online,
            Hostname = "192.168.1.1",
            Type = ServerType.Normal
        };
        var cut = Render<ServerPropertiesSection>(p => p.Add(x => x.Server, server));
        // The properties card renders the actual server fields, not just an empty shell.
        Assert.Contains("web-01", cut.Markup);
        Assert.Contains("192.168.1.1", cut.Markup);
        Assert.Contains("Normal", cut.Markup);   // Type badge text
        Assert.Contains("Online", cut.Markup);   // Status badge text
        cut.WaitForAssertion(() => Assert.Contains("ServerRebootCardTitle", cut.Markup, StringComparison.Ordinal));
    }

    [Fact]
    public void Renders_PropertiesSection_OfflineServer_ShowsOfflineStatus()
    {
        var server = new ServerDetailDto
        {
            Id = 2,
            Name = "db-02",
            Status = ServerStatus.Offline,
            Hostname = "10.0.0.2",
            Type = ServerType.Docker
        };
        var cut = Render<ServerPropertiesSection>(p => p.Add(x => x.Server, server));
        Assert.Contains("Offline", cut.Markup);
        Assert.Contains("Docker", cut.Markup);
    }
}
