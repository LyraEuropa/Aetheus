// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Bunit;

namespace Aetheus.Front.Tests.Shared;

/// <summary>R79: the daily audience chart writes the visitor count on every column and gives each day a
/// hover text (also opened by a tap) that reads its date and both values.</summary>
public sealed class AppWebAnalyticsChartLabelsTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;
    private readonly CultureInfo _previousCulture = CultureInfo.CurrentCulture;

    public AppWebAnalyticsChartLabelsTests()
    {
        // The day text follows the user's culture (DateDisplay.DayMonth): the assertions read the French
        // "20/09", so the culture is pinned instead of inherited from the host. A Linux agent runs with the
        // invariant culture and reads "09/20" (aetheus-nightly #142).
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
        _handler = BunitTestHelper.RegisterServices(this);
    }

    protected override void Dispose(bool disposing)
    {
        CultureInfo.CurrentCulture = _previousCulture;
        base.Dispose(disposing);
    }

    private IRenderedComponent<AppWebAnalyticsView> RenderWithDays(params (int Visitors, long Views)[] days)
    {
        var first = new DateOnly(2026, 9, 20);
        _handler.SetJsonResponse("api/appmonitoring/apps/5/web-analytics?days=30", new AppWebAnalyticsSummaryDto
        {
            Daily = days
                .Select((day, index) => new AppWebAnalyticsPointDto
                {
                    DayUtc = first.AddDays(index),
                    UniqueVisitors = day.Visitors,
                    PageViews = day.Views
                })
                .ToList()
        });
        var cut = Render<AppWebAnalyticsView>(parameters => parameters.Add(component => component.AppId, 5));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("svg")));
        return cut;
    }

    [Fact]
    public void EveryColumn_CarriesTheVisitorCountAsADataLabel()
    {
        var cut = RenderWithDays((12, 40), (7, 19), (31, 88));

        var labels = cut.FindAll(".lyra-chart__labels text").Select(text => text.TextContent.Trim()).ToList();

        Assert.Equal(["12", "7", "31"], labels);
    }

    [Fact]
    public void TheSeriesAreColumns_NotALineWithMarkers()
    {
        var cut = RenderWithDays((12, 40), (7, 19));

        Assert.Equal(4, cut.FindAll(".lyra-chart__columns rect").Count);
        Assert.Empty(cut.FindAll(".lyra-chart__line"));
        Assert.Empty(cut.FindAll(".lyra-chart__markers"));
    }

    [Fact]
    public void EveryDay_HasAHoverText_ThatReadsItsDateAndBothValues()
    {
        var cut = RenderWithDays((12, 40), (7, 19));

        // The hover band of a day (SharedTooltip) is the multi-line text; the columns keep a one-line text of their own.
        var tips = cut.FindAll("[data-lyra-tip]").Select(item => item.GetAttribute("data-lyra-tip")!).Where(tip => tip.Contains('\n')).ToList();

        var firstDay = Assert.Single(tips, tip => tip.Contains("20/09", StringComparison.Ordinal));
        Assert.Contains("UniqueVisitorsPerDay", firstDay, StringComparison.Ordinal);
        Assert.Contains("12", firstDay, StringComparison.Ordinal);
        Assert.Contains("PageViewsPerDay", firstDay, StringComparison.Ordinal);
        Assert.Contains("40", firstDay, StringComparison.Ordinal);
        var secondDay = Assert.Single(tips, tip => tip.Contains("21/09", StringComparison.Ordinal));
        Assert.Contains("19", secondDay, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDataLabels_AreCounts_NotDates()
    {
        var cut = RenderWithDays((12, 40), (7, 19));

        // A point Label would replace the count in the data label and in the hover text.
        Assert.All(
            cut.FindAll(".lyra-chart__labels text"),
            text => Assert.True(long.TryParse(text.TextContent.Trim(), out _), text.TextContent));
    }

    [Fact]
    public void OnAWideScreen_TheDrawingIsTwiceAsWideAsHigh()
    {
        var cut = RenderWithDays((12, 40), (7, 19));

        Assert.EndsWith(" 200 100", cut.Find("svg[role=img], svg[role=group]").GetAttribute("viewBox"));
    }

    [Fact]
    public void UnderFortyRem_TheDrawingIsTallEnoughForReadableText()
    {
        JSInterop.Setup<bool>("Aetheus.isNarrowViewport").SetResult(true);

        var cut = RenderWithDays((12, 40), (7, 19));

        cut.WaitForAssertion(() => Assert.EndsWith(" 120 100", cut.Find("svg[role=img], svg[role=group]").GetAttribute("viewBox")));
    }
}
