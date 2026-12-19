// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Servers.ServerDetailSections;
using Bunit;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>
/// The containers grid opens grouped by compose project. Its groups must follow the container list the
/// page holds, at once: a heartbeat that brings the projects regroups the rows without the reader
/// clicking anything (prod v1.7.28, every container under "no project" until a later render).
/// </summary>
public class DockerContainersTabGroupingTests : BunitContext
{
    public DockerContainersTabGroupingTests()
    {
        BunitTestHelper.RegisterServices(this);
    }

    private static ServerDetailDto Server(params (string Id, string Name, string Project)[] containers) => new()
    {
        Id = 5,
        Name = "docker-server",
        Hostname = "10.0.0.5",
        Type = ServerType.Docker,
        Status = ServerStatus.Online,
        Tags = [],
        Services = [],
        Docker = new DockerDataDto
        {
            Containers = [.. containers.Select(c => new DockerContainerDto
            {
                ContainerId = c.Id,
                Name = c.Name,
                Image = "img:1",
                State = "running",
                Status = "Up 1 hour",
                Project = c.Project
            })],
            Images = [],
            ComposeStacks = [],
            Networks = [],
            Volumes = []
        }
    };

    private static readonly (string, string, string)[] WithProjects =
    [
        ("aaa111", "demo-web", "aetheus-demo"),
        ("bbb222", "demo-db", "aetheus-demo"),
        ("ccc333", "prod-web", "aetheus-prod")
    ];

    private static string[] GroupHeaders(IRenderedComponent<DockerContainersTab> cut) =>
        [.. cut.FindAll("tr.omni-data-grid__group span").Select(span => span.TextContent.Trim())];

    private IRenderedComponent<DockerContainersTab> RenderTab(ServerDetailDto server) =>
        Render<DockerContainersTab>(p => p
            .Add(x => x.Server, server)
            .Add(x => x.ServerId, 5)
            .Add(x => x.InitialLoaded, true));

    [Fact]
    public void Initial_inventory_with_projects_is_grouped_by_project()
    {
        var cut = RenderTab(Server(WithProjects));

        cut.WaitForAssertion(() =>
            Assert.Equal(["aetheus-demo (2)", "aetheus-prod (1)"], GroupHeaders(cut)));
    }

    [Fact]
    public void Heartbeat_bringing_the_projects_regroups_the_rows_without_any_interaction()
    {
        var cut = RenderTab(Server(
            ("aaa111", "demo-web", ""), ("bbb222", "demo-db", ""), ("ccc333", "prod-web", "")));
        cut.WaitForAssertion(() => Assert.Single(GroupHeaders(cut)));

        cut.Render(p => p.Add(x => x.Server, Server(WithProjects)));

        cut.WaitForAssertion(() =>
            Assert.Equal(["aetheus-demo (2)", "aetheus-prod (1)"], GroupHeaders(cut)));
    }
}
