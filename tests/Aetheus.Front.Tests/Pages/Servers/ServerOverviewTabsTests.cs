// SPDX-License-Identifier: EUPL-1.2
using System.Net.Http;
using Aetheus.Front.Components.Servers.ServerDetailSections;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>R1-32: the overview is split in tabs kept in the URL; the essentials come first and the rest is
/// shared out by theme, each tab building its content when it is shown.</summary>
public class ServerOverviewTabsTests : BunitContext
{
    public ServerOverviewTabsTests() => BunitTestHelper.RegisterServices(this);

    private static ServerDetailDto MakeServer() => new()
    {
        Id = 1,
        Name = "web-01",
        Status = ServerStatus.Online,
        Type = ServerType.Normal,
        RecentTasks = [new ServerTaskDto { Name = "nightly-task", Status = TaskExecutionStatus.Success, CreatedAt = DateTime.UtcNow }]
    };

    /// <summary>Opens the overview on one of its tabs, the way the address bar does, before the section renders.</summary>
    internal static void OpenTab(BunitContext context, string? tab) =>
        context.Services.GetRequiredService<BunitNavigationManager>()
            .NavigateTo(tab is null ? "/servers/1/overview" : $"/servers/1/overview?tab={tab}");

    private IRenderedComponent<ServerOverviewSection> RenderOn(string? tab)
    {
        OpenTab(this, tab);
        return Render<ServerOverviewSection>(p => p
            .Add(x => x.Server, MakeServer())
            .Add(x => x.MetricsReceived, true)
            .Add(x => x.MetricsLoadCompleted, true));
    }

    [Fact]
    public void TheSixTabs_AreListedInOrder_WithTheEssentialsFirst()
    {
        var cut = RenderOn(null);

        var tabs = cut.FindAll("[role=tab]").Select(tab => tab.TextContent.Trim()).ToList();

        Assert.Equal(["OverviewTabEssential", "OverviewTabStorage", "OverviewTabRunner", "OverviewTabSsh", "OverviewTabQuality", "OverviewTabTasks"], tabs);
        Assert.Equal(["essential", "storage", "runner", "ssh", "quality", "tasks"], ServerOverviewSection.TabSlugs);
    }

    [Fact]
    public void WithoutATabInTheUrl_TheEssentialsShow_AndTheOtherThemesDoNot()
    {
        var cut = RenderOn(null);

        // Essential information, heartbeat, CPU, memory, disk and the Services tile.
        Assert.Contains("essentials-grid", cut.Markup);
        Assert.Equal(5, cut.FindAll(".metric-tile-grid > *").Count);
        Assert.NotEmpty(cut.FindAll("a.lyra-card--action[href=\"/servers/1/services\"]"));
        // Nothing of the other tabs is built yet.
        Assert.Empty(cut.FindAll(".storage-overview-card"));
        Assert.Empty(cut.FindAll(".overview-feature-card"));
        Assert.Empty(cut.FindAll(".ssh-config-card"));
        Assert.DoesNotContain("nightly-task", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void StorageTab_ShowsTheStorageDiagnostic_Only()
    {
        var cut = RenderOn("storage");

        Assert.Single(cut.FindAll(".storage-overview-card"));
        Assert.Empty(cut.FindAll(".overview-feature-card"));
    }

    [Fact]
    public void RunnerTab_ShowsTheRunnerTheIsolationAndTheAnalysisCapabilities()
    {
        var cut = RenderOn("runner");

        // The pipeline runner (with its toolchain and deploy target), the container isolation and the development
        // workstation (user decision 2026-12-11) and the concurrent pipeline runs (D21-27) tiles.
        Assert.Equal(4, cut.FindAll(".overview-feature-card").Count);
        Assert.Contains("PipelineRunner", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("ContainerIsolation", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("DevelopmentWorkstationHint", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("PipelineConcurrencyHint", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("AnalysisScannerCapabilities", cut.Markup, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll(".storage-overview-card"));
    }

    [Fact]
    public void SshTab_ShowsTheSshConfiguration()
    {
        var cut = RenderOn("ssh");

        Assert.Single(cut.FindAll(".ssh-config-card"));
        Assert.Empty(cut.FindAll(".storage-overview-card"));
    }

    [Fact]
    public void TasksTab_ShowsTheRecentTasks()
    {
        var cut = RenderOn("tasks");

        Assert.Contains("nightly-task", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("RecentTasks", cut.Markup, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll(".ssh-config-card"));
    }

    // R15-9: the tab header is LE's own: an LyraTabs strip whose tabs are LE tab buttons, the active one marked selected,
    // no page class restyling the strip. The underline of the active tab is LE's own (restored in LyraEuropa.Blazor 1.15.5):
    // this test holds the markup contract, the drawn underline is checked in a real browser.
    [Fact]
    public void R15_9_TheTabsAreTheStandardOeTabs()
    {
        var cut = RenderOn("ssh");

        Assert.Equal("tablist", cut.Find(".lyra-tabs__strip > .lyra-tabs__viewport").GetAttribute("role"));
        var tabs = cut.FindAll("[role=tab]");
        Assert.All(tabs, tab => Assert.Contains("lyra-tabs__tab", tab.ClassName, StringComparison.Ordinal));
        var selected = Assert.Single(tabs, tab => tab.GetAttribute("aria-selected") == "true");
        Assert.Contains("OverviewTabSsh", selected.TextContent, StringComparison.Ordinal);
    }

    // R15-7: the Quality tab shows the host quality card of this server, read only when the tab is open.
    [Fact]
    public void R15_7_QualityTab_ShowsTheServersHostQuality()
    {
        var handler = BunitTestHelper.RegisterServices(this);
        handler.SetJsonResponse(HttpMethod.Get, "host-quality", new List<ServerQualityDto>
        {
            new()
            {
                ServerId = 1, ServerName = "web-01", State = HostVulnerabilityWatchState.Watched,
                OsName = "Ubuntu 24.04.1 LTS", Grade = AnalysisGrade.C, Counts = new() { High = 2 }, MatchedAt = DateTime.UtcNow
            }
        });

        var cut = RenderOn("quality");

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid=server-overview-quality]")));
        Assert.NotEmpty(cut.FindAll("[data-testid=server-quality-overview-card]"));
        Assert.Contains("Ubuntu 24.04.1 LTS", cut.Markup, StringComparison.Ordinal);
        Assert.Contains(handler.Requests, r => r.Url.Contains("host-quality?serverId=1", StringComparison.Ordinal));
        Assert.Empty(cut.FindAll(".ssh-config-card"));

        cut.Find(".server-overview-quality-open").Click();
        Assert.EndsWith("/servers/1/quality", Services.GetRequiredService<BunitNavigationManager>().Uri, StringComparison.Ordinal);
    }

    // R15-8: the update action is on a Linux server's essentials, never on a Windows server's.
    [Theory]
    [InlineData("Ubuntu 24.04.1 LTS", true)]
    [InlineData("Microsoft Windows 11 Pro 10.0.26300", false)]
    public void R15_8_TheUpdateActionIsOfferedOnLinuxOnly(string os, bool offered)
    {
        OpenTab(this, null);
        var cut = Render<ServerOverviewSection>(p => p
            .Add(x => x.Server, MakeServer() with { OsDescription = os })
            .Add(x => x.MetricsLoadCompleted, true));

        Assert.Equal(offered, cut.FindAll(".server-system-update-card").Count == 1);
    }
}
