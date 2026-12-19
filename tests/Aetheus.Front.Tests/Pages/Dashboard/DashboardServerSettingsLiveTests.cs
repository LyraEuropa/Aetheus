// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Tests.TestDoubles;
using Bunit;

namespace Aetheus.Front.Tests.Pages;

/// <summary>
/// O-20: the home page and the enlarged servers table read the servers again when an admin changes a server's
/// settings (name, tags, pipeline runner, container isolation, development workstation). The back broadcasts that
/// as ServerUpdated to the all-servers group both pages join; before, only a heartbeat refreshed them, never for an
/// offline server.
/// </summary>
public sealed class DashboardServerSettingsLiveTests : BunitContext
{
    private const string Dashboard = "api/monitoring/dashboard";
    private readonly BunitTestHelper.TestHandler _handler;

    public DashboardServerSettingsLiveTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        this.UseInMemoryHubs();
        BunitTestHelper.SetOnboardingWizardResponses(_handler);
        _handler.SetJsonResponse(HttpMethod.Get, "api/appmonitoring/summary", new AppMonitoringSummaryDto());
        _handler.SetJsonResponse("monitoring/dashboard", new DashboardOverviewDto
        {
            Servers = [new ServerDto { Id = 5, Hostname = "srv-five", Status = ServerStatus.Offline }],
            RecentRuns = [],
            Projects = []
        });
    }

    private InMemoryHubServer Servers => this.Hub("servers");

    private int DashboardReads() =>
        _handler.RequestsSnapshot().Count(r => r.Method == "GET" && r.Url.Contains(Dashboard, StringComparison.Ordinal));

    private async Task AServerUpdate_ReadsTheServersAgainAsync()
    {
        await Servers.WhenInvokedAsync("JoinAllServers");
        await _handler.WhenGetAsync(Dashboard);
        var before = DashboardReads();

        await Servers.PushAsync("ServerUpdated", new ServerDto { Id = 5, Hostname = "srv-five", PipelineRunnerEnabled = true });

        await _handler.WhenGetAsync(Dashboard, count: before + 1);
    }

    [Fact]
    public async Task Home_ReadsTheServersAgain_WhenAServerSettingChanges()
    {
        Render<Home>();

        await AServerUpdate_ReadsTheServersAgainAsync();
    }

    [Fact]
    public async Task TheEnlargedServersTable_ReadsTheServersAgain_WhenAServerSettingChanges()
    {
        Render<DashboardExpanded>(parameters => parameters.Add(page => page.Table, "servers"));

        await AServerUpdate_ReadsTheServersAgainAsync();
    }
}
