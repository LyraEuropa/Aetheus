// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Dashboards;
using Bunit;
using LyraEuropa.Blazor.Components;

namespace Aetheus.Front.Tests.Shared;

/// <summary>A status count is a number badge (recette R-44, rule of 2026-10-25): the count and the status
/// name, no icon, the name visible at every width.</summary>
public sealed class StatusCountBadgeTests : BunitContext
{
    [Fact]
    public void Badge_CarriesCountNameAndTooltip_ButNoIcon()
    {
        BunitTestHelper.RegisterServices(this);

        var cut = Render<StatusCountBadge>(p => p
            .Add(x => x.Count, 20)
            .Add(x => x.Label, "Succeeded")
            .Add(x => x.Tone, LyraTone.Success));

        var badge = cut.Find(".lyra-badge.status-count-badge.lyra-badge--success");
        Assert.Equal("Succeeded", badge.GetAttribute("title"));
        Assert.Equal("20", badge.QuerySelector(".status-count-badge__count")!.TextContent);
        Assert.Equal("Succeeded", badge.QuerySelector(".status-count-badge__label")!.TextContent);
        Assert.Null(badge.QuerySelector(".lyra-icon"));
        Assert.Equal("20 Succeeded", badge.TextContent.Trim());
    }

    [Fact]
    public void WithAnIcon_AlsoDrawsTheNarrowBadge_WithTheNumberTheIconAndTheWholeText()
    {
        BunitTestHelper.RegisterServices(this);

        var cut = Render<StatusCountBadge>(p => p
            .Add(x => x.Count, 20)
            .Add(x => x.Label, "Succeeded")
            .Add(x => x.Tone, LyraTone.Success)
            .Add(x => x.Icon, LyraIconName.Check));

        // The text badge keeps its number and name, no icon, and is the one a narrow tile hides.
        var wide = cut.Find(".lyra-badge.status-count-badge");
        Assert.Contains("status-count-badge--wide", wide.ClassName, StringComparison.Ordinal);
        Assert.Null(wide.QuerySelector(".lyra-icon"));
        Assert.Equal("20 Succeeded", wide.TextContent.Trim());

        // The narrow badge is the number and an icon; the status name is its title and its accessible name.
        var narrow = cut.Find(".lyra-badge.status-count-badge-narrow.lyra-badge--success");
        Assert.NotNull(narrow.QuerySelector(".lyra-icon"));
        Assert.Equal("20", narrow.TextContent.Trim());
        Assert.Equal("Succeeded", narrow.GetAttribute("title"));
        Assert.Equal("20 Succeeded", narrow.GetAttribute("aria-label"));
        Assert.Equal("img", narrow.GetAttribute("role"));
    }

    [Fact]
    public void WithoutAnIcon_KeepsTheNameVisibleAtEveryWidth_AndDrawsNoNarrowBadge()
    {
        BunitTestHelper.RegisterServices(this);

        var cut = Render<StatusCountBadge>(p => p
            .Add(x => x.Count, 4)
            .Add(x => x.Label, "Failed"));

        Assert.Empty(cut.FindAll(".status-count-badge-narrow"));
        Assert.DoesNotContain("status-count-badge--wide", cut.Find(".lyra-badge").ClassName, StringComparison.Ordinal);
    }

    [Fact]
    public void ZeroCount_RendersNothing()
    {
        BunitTestHelper.RegisterServices(this);

        var cut = Render<StatusCountBadge>(p => p
            .Add(x => x.Count, 0)
            .Add(x => x.Label, "Failed"));

        Assert.Empty(cut.FindAll(".lyra-badge"));
    }

    [Fact]
    public void Dashboard_RecentRunsAndMonitoredApps_UseTheStatusCountBadge()
    {
        var handler = BunitTestHelper.RegisterServices(this, authenticated: true);
        BunitTestHelper.SetOnboardingWizardResponses(handler);
        handler.SetJsonResponse(HttpMethod.Get, "api/appmonitoring/summary",
            new AppMonitoringSummaryDto { UpCount = 20, DownCount = 5 });
        handler.SetJsonResponse("api/monitoring/dashboard", new DashboardOverviewDto
        {
            RecentRuns =
            [
                new PipelineRunDto { Id = 1, PipelineId = 1, PipelineName = "CI", Status = PipelineStatus.Success, StartedAt = DateTime.UtcNow.AddMinutes(-10) },
                new PipelineRunDto { Id = 2, PipelineId = 1, PipelineName = "CI", Status = PipelineStatus.Failed, StartedAt = DateTime.UtcNow.AddMinutes(-5) }
            ],
            Servers = [],
            Projects = []
        });

        var cut = Render<Home>();

        cut.WaitForAssertion(() =>
        {
            var badges = cut.FindAll(".status-count-badge");
            // The recent-runs tile shows no success/failed count (R-36), only the two monitored-app badges here.
            Assert.Equal(2, badges.Count);
            Assert.Contains(badges, b => b.ClassList.Contains("lyra-badge--success") && b.TextContent.Trim() == "20 AppHealthUp");
            Assert.Contains(badges, b => b.ClassList.Contains("lyra-badge--danger") && b.TextContent.Trim() == "5 AppHealthDown");
            Assert.Empty(cut.FindAll(".status-count-badge .lyra-icon"));
        });
    }
}
