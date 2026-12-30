// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Servers.ServerDetailSections;
using Bunit;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>
/// A1206-2: inspecting a container and opening a stack's resolved Compose file print the environment, so both take
/// the permission of R-11. Whoever lacks it is offered neither the menu entry nor the row click.
/// </summary>
public sealed class ServerDockerEnvironmentGatingTests : BunitContext
{
    private const int ServerId = 20;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheEntriesAndTheRowClick_FollowTheEnvironmentPermission(bool held)
    {
        var handler = BunitTestHelper.RegisterServices(this,
            extraPermissionKeys: held ? [PermissionKeys.ServerDockerContainerEnvView] : null);
        handler.SetJsonResponse($"api/servers/{ServerId}/docker/containers/abc123def456/inspect", new { });
        handler.SetJsonResponse($"api/servers/{ServerId}/docker/compose/monitoring/file", new { });

        var containers = Render<DockerContainersTab>(p => p.Add(x => x.Server, Server()).Add(x => x.ServerId, ServerId));
        containers.Find("tbody [aria-label='MoreActions']").Click();
        Assert.Equal(held, containers.Markup.Contains("DockerInspect", StringComparison.Ordinal));
        Assert.Contains("DockerFileBrowser", containers.Markup, StringComparison.Ordinal);
        containers.InvokeAsync(() => containers.Instance.InspectFromRowAsync(Server().Docker!.Containers[0]));

        var compose = Render<DockerComposeTab>(p => p.Add(x => x.ServerId, ServerId).Add(x => x.Stacks, Server().Docker!.ComposeStacks));
        compose.Find(".lyra-overflow-menu__trigger").Click();
        Assert.Equal(held, compose.FindAll(".lyra-menu__item[title='EditCompose']").Count == 1);
        compose.InvokeAsync(() => compose.Instance.OpenFromRowAsync(Server().Docker!.ComposeStacks[0]));

        var asked = handler.Requests.Where(r => r.Url.EndsWith("/inspect", StringComparison.Ordinal) || r.Url.EndsWith("/file", StringComparison.Ordinal));
        Assert.Equal(held ? 2 : 0, asked.Count());
    }

    private static ServerDetailDto Server() => new()
    {
        Id = ServerId,
        Name = "docker-srv",
        Hostname = "10.0.0.1",
        Type = ServerType.Docker,
        Status = ServerStatus.Online,
        Docker = new DockerDataDto
        {
            Containers = [new DockerContainerDto { ContainerId = "abc123def456", Name = "nginx", Image = "nginx:latest", State = "running", Status = "Up 2h" }],
            ComposeStacks = [new DockerComposeStackDto { Name = "monitoring", Status = "running(3)", RunningCount = 3, TotalCount = 3 }]
        }
    };
}
