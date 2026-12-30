// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using Aetheus.Front.Components.Monitoring;
using Bunit;

namespace Aetheus.Front.Tests.Pages.Monitoring;

/// <summary> One page lists every supervised app, all projects together, with the last event it
/// sent, which is what distinguishes "collected, then stopped" from "never configured". </summary>
public sealed class SupervisionTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public SupervisionTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        // The page also lists the storage of each project.
        _handler.SetJsonResponse("api/data-storage/projects", new ProjectStorageReportDto());
    }

    [Fact]
    public void ListsAppsOfEveryProject_WithTheirLastEvent_OrNever()
    {
        var lastEvent = new DateTime(2026, 8, 28, 21, 57, 0, DateTimeKind.Utc);
        _handler.SetJsonResponse("api/appmonitoring/summary", new AppMonitoringSummaryDto
        {
            Applications =
            [
                new MonitoredAppStatusDto { Id = 3, Name = "Aetheus", ProjectId = 1, ProjectName = "Aetheus", CurrentStatus = AppHealthStatus.Up, LastEventAt = lastEvent },
                new MonitoredAppStatusDto { Id = 8, Name = "Orpheus web", ProjectId = 4, ProjectName = "Orpheus", CurrentStatus = AppHealthStatus.Unknown }
            ]
        });

        var cut = Render<Supervision>();

        cut.WaitForAssertion(() => Assert.Contains("Orpheus web", cut.Markup, StringComparison.Ordinal));
        // Each application opens its project's supervision page on itself.
        Assert.Contains("href=\"/projects/1/monitoring?app=3\"", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("href=\"/projects/4/monitoring?app=8\"", cut.Markup, StringComparison.Ordinal);
        Assert.Contains(lastEvent.ToLocalTime().ToString("g"), cut.Markup, StringComparison.Ordinal);
        Assert.Contains("NeverReceived", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void D22_ThePageKeepsItsTitle_WithoutTilesNorTheAudienceNote()
    {
        _handler.SetJsonResponse("api/appmonitoring/summary", new AppMonitoringSummaryDto
        {
            UpCount = 2,
            Applications = [new MonitoredAppStatusDto { Id = 3, Name = "Aetheus", ProjectId = 1, CurrentStatus = AppHealthStatus.Up }]
        });

        var cut = Render<Supervision>();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".supervision-projects-grid")));
        Assert.Contains("Supervision", cut.Markup, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll(".lyra-stat-tile"));
        Assert.DoesNotContain("SupervisionAudienceNote", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void AFailedLoad_SaysSo_InsteadOfAnEmptyList()
    {
        _handler.SetResponse(HttpMethod.Get, "api/appmonitoring/summary", HttpStatusCode.InternalServerError);

        var cut = Render<Supervision>();

        cut.WaitForAssertion(() => Assert.Contains("GridLoadFailed", cut.Markup, StringComparison.Ordinal));
        Assert.DoesNotContain("NoMonitoredApps", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void PLAN013Lot6_ANonAdministrator_DoesNotSeeTheReclaimAction()
    {
        _handler.SetJsonResponse("api/appmonitoring/summary", new AppMonitoringSummaryDto());

        var cut = Render<Supervision>();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".supervision-projects-grid")));
        Assert.DoesNotContain("ReclaimSpaceTab", cut.Markup, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll(".supervision-tabs"));
        Assert.DoesNotContain(_handler.Requests, request => request.Url.Contains("reclaim", StringComparison.Ordinal));
    }

    [Fact]
    public void R171_ThePageHasNoExplanatoryParagraph()
    {
        _handler.SetJsonResponse("api/appmonitoring/summary", new AppMonitoringSummaryDto());

        var cut = Render<Supervision>();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".supervision-projects-grid")));
        Assert.DoesNotContain("SupervisionDescription", cut.Markup, StringComparison.Ordinal);
    }
}
