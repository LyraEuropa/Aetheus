// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Servers.ServerDetailSections;
using Bunit;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>
/// Recette R-80: the host-access tab lists exactly the containers the containers tab's warning counts (inspected,
/// with a host-escape flag no Aetheus role explains), shows the comment saved for each by name, and offers the
/// edit only to a server administrator. The warning leads to the tab.
/// </summary>
public class DockerHostAccessTabTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public DockerHostAccessTabTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        _handler.SetJsonResponse("api/servers/5/docker/container-notes", new List<DockerContainerNoteDto>
        {
            new() { ContainerName = "atlas-prod-turn", Comment = "HostNetwork pour coturn (TURN/UDP).", UpdatedBy = "admin" },
            new() { ContainerName = "gone-container", Comment = "Note of a container no longer there." }
        });
    }

    private static DockerContainerDto Container(string id, string name, DockerContainerRisks risks,
        AetheusContainerRole role = AetheusContainerRole.None, bool inspected = true, string project = "") => new()
        {
            ContainerId = id,
            Name = name,
            Image = "img:1",
            State = "running",
            Status = "Up 1 hour",
            Project = project,
            SecurityInspected = inspected,
            Risks = risks,
            AetheusRole = role
        };

    private static readonly List<DockerContainerDto> Containers =
    [
        Container("aaa111aaa111", "atlas-prod-turn", DockerContainerRisks.HostNetwork, project: "atlas-prod"),
        Container("bbb222bbb222", "buildx_buildkit_aetheus-agent0", DockerContainerRisks.Privileged),
        // Explained by its role: not counted by the warning, not listed.
        Container("ccc333ccc333", "buildx_buildkit_ci0", DockerContainerRisks.Privileged, AetheusContainerRole.BuildKitBuilder),
        // No flag at all.
        Container("ddd444ddd444", "atlas-prod-web", DockerContainerRisks.None, project: "atlas-prod"),
        // Not inspected: unknown, never listed as reaching the host.
        Container("eee555eee555", "legacy", DockerContainerRisks.Privileged, inspected: false)
    ];

    private IRenderedComponent<DockerHostAccessTab> RenderTab(bool canAdmin) =>
        Render<DockerHostAccessTab>(p => p
            .Add(x => x.ServerId, 5)
            .Add(x => x.Containers, Containers)
            .Add(x => x.CanAdmin, canAdmin));

    private static List<string> ListedNames(IRenderedComponent<DockerHostAccessTab> cut) =>
        [.. cut.FindAll("tbody tr").Select(row => row.QuerySelector("td")?.TextContent.Trim() ?? string.Empty)
            .Where(name => name.Length > 0)];

    [Fact]
    public void Lists_only_the_containers_the_warning_counts()
    {
        var cut = RenderTab(canAdmin: false);

        cut.WaitForAssertion(() =>
            Assert.Equal(["atlas-prod-turn", "buildx_buildkit_aetheus-agent0"], ListedNames(cut)));
        Assert.Equal(Containers.Count(DockerContainerSecurity.CanReachHost), ListedNames(cut).Count);
    }

    [Fact]
    public void Shows_the_comment_saved_for_the_container_name()
    {
        var cut = RenderTab(canAdmin: false);

        cut.WaitForAssertion(() => Assert.Contains("HostNetwork pour coturn (TURN/UDP).", cut.Markup, StringComparison.Ordinal));
        Assert.DoesNotContain("Note of a container no longer there.", cut.Markup, StringComparison.Ordinal);
        Assert.NotEmpty(cut.FindAll("[data-docker-risk='HostNetwork']"));
    }

    /// <summary>AL27: the text of the risk column names every flag.</summary>
    [Fact]
    public void Risk_text_names_every_flag()
    {
        var every = Enum.GetValues<DockerContainerRisks>().Aggregate((all, risk) => all | risk);
        var cut = Render<DockerHostAccessTab>(p => p
            .Add(x => x.ServerId, 5)
            .Add(x => x.Containers, [Container("fff666fff666", "probe", every)]));

        var row = Assert.Single(cut.FindComponent<LyraDataGrid<DockerHostAccessTab.HostAccessRow>>().Instance.Items!);
        Assert.Equal(Enum.GetValues<DockerContainerRisks>().Length - 1, row.RiskText.Split(", ").Length);
    }

    [Fact]
    public void Edit_is_hidden_without_server_admin()
    {
        var cut = RenderTab(canAdmin: false);

        cut.WaitForAssertion(() => Assert.Equal(2, ListedNames(cut).Count));
        Assert.Empty(cut.FindAll(".docker-host-access-edit"));
    }

    [Fact]
    public void Edit_is_offered_to_a_server_admin_on_each_row()
    {
        var cut = RenderTab(canAdmin: true);

        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".docker-host-access-edit").Count));
    }

    /// <summary>The Docker section renders every tab on each visit, offline agent included: without a container to list,
    /// the tab sends no request; the comments are read once a listed container appears (heartbeat).</summary>
    [Fact]
    public void Reads_the_comments_only_once_a_container_can_reach_the_host()
    {
        var harmless = Containers.Where(c => !DockerContainerSecurity.CanReachHost(c)).ToList();
        var cut = Render<DockerHostAccessTab>(p => p
            .Add(x => x.ServerId, 5)
            .Add(x => x.Containers, harmless));

        Assert.DoesNotContain(_handler.RequestsSnapshot(), r => r.Url.EndsWith("/docker/container-notes", StringComparison.Ordinal));

        cut.Render(p => p.Add(x => x.Containers, Containers));

        cut.WaitForAssertion(() => Assert.Contains("HostNetwork pour coturn (TURN/UDP).", cut.Markup, StringComparison.Ordinal));
        Assert.Single(_handler.RequestsSnapshot(), r => r.Url.EndsWith("/docker/container-notes", StringComparison.Ordinal));
    }

    [Fact]
    public void Containers_tab_warning_links_to_the_host_access_tab()
    {
        var server = new ServerDetailDto
        {
            Id = 5,
            Name = "atlas-prod",
            Hostname = "10.0.0.5",
            Type = ServerType.Docker,
            Status = ServerStatus.Online,
            Tags = [],
            Services = [],
            Docker = new DockerDataDto { Containers = Containers, Images = [], ComposeStacks = [], Networks = [], Volumes = [] }
        };

        var cut = Render<DockerContainersTab>(p => p
            .Add(x => x.Server, server)
            .Add(x => x.ServerId, 5)
            .Add(x => x.InitialLoaded, true));

        var link = cut.Find(".docker-risk-summary a");
        Assert.Contains($"tab={DockerHostAccessTab.Slug}", link.GetAttribute("href"), StringComparison.Ordinal);
    }
}
