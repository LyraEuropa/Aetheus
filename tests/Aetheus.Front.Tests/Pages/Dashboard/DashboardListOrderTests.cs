// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Dashboards;
using Aetheus.Front.Components.Shared;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;

namespace Aetheus.Front.Tests.Pages;

/// <summary>D19-1: on the dashboard, the recent runs read the runs in progress first then the most recently finished; the projects and the
/// supervised applications are alphabetical (culture-aware, case-insensitive), whatever order the server sent.</summary>
public sealed class DashboardListOrderTests : BunitContext
{
    private static readonly DateTime Now = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);

    private readonly BunitTestHelper.TestHandler _handler;

    public DashboardListOrderTests() => _handler = BunitTestHelper.RegisterServices(this);

    private IRenderedComponent<Home> RenderHome(IEnumerable<PipelineRunDto> runs, IEnumerable<ProjectDto> projects, IEnumerable<MonitoredAppStatusDto> applications)
    {
        _handler.SetJsonResponse(HttpMethod.Get, "api/appmonitoring/summary", new AppMonitoringSummaryDto { Applications = [.. applications] });
        BunitTestHelper.SetOnboardingWizardResponses(_handler);
        _handler.SetJsonResponse("monitoring/dashboard", new DashboardOverviewDto { TotalProjects = 4, Servers = [], RecentRuns = [.. runs] });
        _handler.SetPaginatedJsonResponse(HttpMethod.Get, "api/projects", projects.ToList());
        var cut = Render<Home>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".dashboard-projects-grid tbody tr")));
        return cut;
    }

    private static PipelineRunDto Run(int id, string name, PipelineStatus status, DateTime startedAt, DateTime? completedAt = null) => new()
    {
        Id = id,
        BuildNumber = id,
        PipelineId = id,
        PipelineName = name,
        Status = status,
        StartedAt = startedAt,
        CompletedAt = completedAt
    };

    private static List<string> NamesIn(IRenderedComponent<Home> cut, string tableSelector, string cellSelector) =>
        [.. cut.FindAll($"{tableSelector} {cellSelector}").Select(cell => cell.TextContent.Trim())];

    [Fact]
    public void TheProjectsTable_IsAlphabetical_IgnoringCase_WhateverTheServerOrder()
    {
        var cut = RenderHome([],
            [
                new ProjectDto { Id = 1, Name = "zeta" },
                new ProjectDto { Id = 2, Name = "Beta" },
                new ProjectDto { Id = 3, Name = "alpha" },
                new ProjectDto { Id = 4, Name = "Gamma" }
            ], []);

        var order = cut.FindAll(".dashboard-projects-grid tbody a[href^='/projects/']").Select(link => link.TextContent.Trim()).ToList();

        Assert.Equal(["alpha", "Beta", "Gamma", "zeta"], order);
    }

    [Fact]
    public void TheRecentRuns_ListTheRunsInProgressFirst_ThenTheMostRecentlyFinished()
    {
        var cut = RenderHome(
            [
                Run(1, "finished-early", PipelineStatus.Success, Now.AddHours(-3), Now.AddHours(-1)),
                Run(2, "finished-late", PipelineStatus.Failed, Now.AddHours(-5), Now.AddMinutes(-30)),
                Run(3, "running-old", PipelineStatus.Running, Now.AddHours(-10)),
                Run(4, "running-new", PipelineStatus.Running, Now.AddHours(-1))
            ],
            [new ProjectDto { Id = 1, Name = "p" }], []);

        cut.WaitForAssertion(() =>
        {
            var order = cut.FindAll(".pipeline-runs-grid tbody a.pipeline-name-link").Select(link => link.TextContent.Trim()).ToList();
            Assert.Equal(["running-new", "running-old", "finished-late", "finished-early"], order);
        });
    }

    [Fact]
    public void TheRecentRuns_ShowTwentyGroups_NotTen()
    {
        var cut = RenderHome(
            Enumerable.Range(1, 25).Select(i => Run(i, $"pipeline-{i:00}", PipelineStatus.Success, Now.AddHours(-i - 1), Now.AddHours(-i))),
            [new ProjectDto { Id = 1, Name = "p" }], []);

        cut.WaitForAssertion(() =>
        {
            var order = NamesIn(cut, ".pipeline-runs-grid tbody", "a.pipeline-name-link");
            Assert.Equal(20, order.Count);
            Assert.Equal("pipeline-01", order[0]);
            Assert.Equal("pipeline-20", order[^1]);
        });
    }

    [Fact]
    public void TheRecentRuns_AGroupWhoseChainedRunIsInProgress_ReadsFirst()
    {
        var parent = Run(1, "candidate", PipelineStatus.Success, Now.AddHours(-9), Now.AddHours(-8)) with
        {
            Steps = [new PipelineStepRunDto { Id = 100, TriggeredRunId = 2 }]
        };
        var cut = RenderHome(
            [
                Run(3, "finished-recent", PipelineStatus.Success, Now.AddHours(-1), Now.AddMinutes(-5)),
                parent,
                Run(2, "deploy-prod", PipelineStatus.WaitingForApproval, Now.AddHours(-8))
            ],
            [new ProjectDto { Id = 1, Name = "p" }], []);

        cut.WaitForAssertion(() =>
        {
            var order = NamesIn(cut, ".pipeline-runs-grid tbody", "a.pipeline-name-link");
            Assert.Equal("candidate", order[0]);
        });
    }

    [Fact]
    public void TheServers_AreAlphabeticalByHostname_IgnoringCase_WhateverTheHeartbeatAndStatus()
    {
        var servers = new List<ServerDto>
        {
            new() { Id = 1, Name = "a", Hostname = "zeta", Status = ServerStatus.Online, LastHeartbeat = Now },
            new() { Id = 2, Name = "b", Hostname = "Beta", Status = ServerStatus.Offline, LastHeartbeat = Now.AddDays(-3) },
            new() { Id = 3, Name = "c", Hostname = "alpha", Status = ServerStatus.Online, LastHeartbeat = Now.AddHours(-1) },
            new() { Id = 4, Name = "d", Hostname = "Gamma", Status = ServerStatus.Offline, LastHeartbeat = Now.AddMinutes(-1) }
        };

        Assert.Equal(["alpha", "Beta", "Gamma", "zeta"], DashboardServersGrid.InHostnameOrder(servers).Select(server => server.Hostname));

        _handler.SetJsonResponse(HttpMethod.Get, "api/appmonitoring/summary", new AppMonitoringSummaryDto { Applications = [] });
        BunitTestHelper.SetOnboardingWizardResponses(_handler);
        _handler.SetJsonResponse("monitoring/dashboard", new DashboardOverviewDto { TotalProjects = 1, Servers = servers, RecentRuns = [] });
        _handler.SetPaginatedJsonResponse(HttpMethod.Get, "api/projects", new List<ProjectDto> { new() { Id = 1, Name = "p" } });
        var cut = Render<Home>();

        cut.WaitForAssertion(() =>
        {
            var order = cut.FindAll("a[href^='/servers/'][href$='/overview']").Select(link => link.TextContent.Trim()).ToList();
            Assert.Equal(["alpha", "Beta", "Gamma", "zeta"], order);
        });
    }

    [Fact]
    public void TheApplications_AreAlphabetical_IgnoringCase_Whatever_TheServerOrder()
    {
        var applications = new[]
        {
            new MonitoredAppStatusDto { Id = 1, Name = "zeta", ProjectId = 1 },
            new MonitoredAppStatusDto { Id = 2, Name = "Beta", ProjectId = 1 },
            new MonitoredAppStatusDto { Id = 3, Name = "alpha", ProjectId = 1 }
        };

        Assert.Equal(["alpha", "Beta", "zeta"], MonitoredAppsStatusGrid.InNameOrder(applications).Select(app => app.Name));
        Assert.Empty(MonitoredAppsStatusGrid.InNameOrder(null));
    }

    [Fact]
    public void TheApplicationsTile_IsAlphabetical_OnTheDashboard()
    {
        var cut = RenderHome([], [new ProjectDto { Id = 1, Name = "p" }],
            [
                new MonitoredAppStatusDto { Id = 1, Name = "zeta", ProjectId = 1 },
                new MonitoredAppStatusDto { Id = 2, Name = "Beta", ProjectId = 1 },
                new MonitoredAppStatusDto { Id = 3, Name = "alpha", ProjectId = 1 }
            ]);

        cut.WaitForAssertion(() =>
        {
            var order = cut.FindAll("a[href*='/monitoring?app=']").Select(link => link.TextContent.Trim()).ToList();
            Assert.Equal(["alpha", "Beta", "zeta"], order);
        });
    }
}
