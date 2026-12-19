// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Servers.Sections;
using Aetheus.Front.Components.Servers.ServerDetailSections;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>
/// O-20: the server pages that read their own data (not pushed with the server state) follow its changes without a
/// reload. The projects page reads its grid again on an <c>EntityChanged</c> of a project; the applications, modules
/// and properties pages read their data again when a task of the server ends (<c>TaskCompleted</c> on the server
/// group the loader joins). Each test counts the reads of the page's data before and after the push.
/// </summary>
public sealed class ServerSectionsLiveTests : BunitContext
{
    private const int Sid = 1;
    private readonly BunitTestHelper.TestHandler _handler;

    public ServerSectionsLiveTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        this.UseInMemoryHubs();
        Services.GetRequiredService<PermissionService>().SetPermissions([], isAdmin: true);
        _handler.SetJsonResponse("api/servers/1", new ServerDetailDto
        {
            Id = Sid,
            Name = "web-1",
            Hostname = "web-1",
            Type = ServerType.Normal,
            Status = ServerStatus.Online
        });
        _handler.SetJsonResponse("api/monitoring/servers/1/metrics", new List<ServerMetricDto>());
    }

    private InMemoryHubServer Entities => this.Hub("entities");

    private InMemoryHubServer Servers => this.Hub("servers");

    private int Reads(string url) =>
        _handler.RequestsSnapshot().Count(r => r.Method == "GET" && r.Url.Contains(url, StringComparison.Ordinal));

    private async Task<ServerDetailLoader> LoaderAsync()
    {
        var loader = new ServerDetailLoader(
            Services.GetRequiredService<ApiClient>(),
            Services.GetRequiredService<HubConnectionFactory>(),
            Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>(),
            NullLogger<ServerDetailLoader>.Instance);
        await loader.EnsureLoadedAsync(Sid, Xunit.TestContext.Current.CancellationToken);
        await Servers.WhenInvokedAsync("JoinServerGroup");
        return loader;
    }

    private Task TaskEndedAsync(int serverId = Sid) => Servers.PushAsync("TaskCompleted", new TaskCompletedNotification
    {
        TaskId = 90,
        ServerId = serverId,
        TaskName = "Deploy",
        Status = TaskExecutionStatus.Success
    });

    [Fact]
    public async Task TheProjectsOfAServer_AreReadAgain_WhenAProjectChanges()
    {
        _handler.SetPaginatedJsonResponse("api/servers/1/projects", new List<ProjectDto> { new() { Id = 3, Name = "shop" } });
        Render<ServerProjectsSection>(p => p.Add(x => x.ServerId, Sid));
        await Entities.WhenInvokedAsync("JoinEntityUpdates");
        Assert.Equal([(int)ResourceType.Project], Entities.IntArguments("JoinEntityUpdates"));
        await _handler.WhenGetAsync("api/servers/1/projects");
        var before = Reads("api/servers/1/projects");

        await Entities.PushAsync("EntityChanged", ResourceType.Vault, 4, "Updated");
        Assert.Equal(before, Reads("api/servers/1/projects"));

        await Entities.PushAsync("EntityChanged", ResourceType.Project, 3, "Updated");
        await _handler.WhenGetAsync("api/servers/1/projects", before + 1);
    }

    [Fact]
    public async Task TheProjectsOfAServer_LeaveTheProjectUpdates_WhenThePageCloses()
    {
        _handler.SetPaginatedJsonResponse("api/servers/1/projects", new List<ProjectDto>());
        Render<ServerProjectsSection>(p => p.Add(x => x.ServerId, Sid));
        await Entities.WhenInvokedAsync("JoinEntityUpdates");

        await DisposeComponentsAsync();

        await Entities.WhenInvokedAsync("LeaveEntityUpdates");
        Assert.Equal([(int)ResourceType.Project], Entities.IntArguments("LeaveEntityUpdates"));
    }

    [Fact]
    public async Task TheApplicationsPage_ReadsTheApplicationsAgain_WhenATaskOfTheServerEnds()
    {
        _handler.SetPaginatedJsonResponse("api/servers/1/apps", new List<ServerAppDto> { new() { Id = 1, Name = "nginx" } });
        _handler.SetJsonResponse("api/servers/1/apps/filter-values", new ServerAppFilterValuesDto());
        await using var loader = await LoaderAsync();
        var cut = Render<Apps>(p => p.Add(x => x.Id, Sid).AddCascadingValue("ServerLoader", loader));
        cut.WaitForAssertion(() => Assert.Contains("nginx", cut.Markup));
        var before = Reads("api/servers/1/apps?");

        await TaskEndedAsync();

        await _handler.WhenGetAsync("api/servers/1/apps?", before + 1);
    }

    [Fact]
    public async Task TheModulesPage_ReadsTheModulesAgain_WhenATaskOfTheServerEnds_AndShowsTheNewOne()
    {
        _handler.SetJsonResponse("api/servers/1/modules", new List<ServerModuleDto> { new() { Id = 1, Name = "nginx" } });
        await using var loader = await LoaderAsync();
        var cut = Render<Modules>(p => p.Add(x => x.Id, Sid).AddCascadingValue("ServerLoader", loader));
        cut.WaitForAssertion(() => Assert.Contains("nginx", cut.Markup));

        _handler.SetJsonResponse("api/servers/1/modules", new List<ServerModuleDto>
        {
            new() { Id = 1, Name = "nginx" },
            new() { Id = 2, Name = "postgresql" }
        });
        await TaskEndedAsync();

        cut.WaitForAssertion(() => Assert.Contains("postgresql", cut.Markup));
    }

    [Fact]
    public async Task TheModulesPage_IgnoresATaskOfAnotherServer()
    {
        _handler.SetJsonResponse("api/servers/1/modules", new List<ServerModuleDto>());
        await using var loader = await LoaderAsync();
        Render<Modules>(p => p.Add(x => x.Id, Sid).AddCascadingValue("ServerLoader", loader));
        await _handler.WhenGetAsync("api/servers/1/modules");
        var before = Reads("api/servers/1/modules");

        await TaskEndedAsync(serverId: 2);

        Assert.Equal(before, Reads("api/servers/1/modules"));
    }

    [Fact]
    public async Task ThePropertiesPage_ReadsTheRebootScheduleAgain_WhenATaskOfTheServerEnds()
    {
        _handler.SetJsonResponse("api/servers/1/reboot-schedule", new ServerRebootScheduleDto
        {
            ServerId = Sid,
            ServerName = "web-1",
            Enabled = true,
            Hour = 2,
            TimeZoneId = "UTC",
            LastOutcome = RebootScheduleOutcome.None
        });
        await using var loader = await LoaderAsync();
        Render<Properties>(p => p.Add(x => x.Id, Sid).AddCascadingValue("ServerLoader", loader));
        await _handler.WhenGetAsync("api/servers/1/reboot-schedule");
        var before = Reads("api/servers/1/reboot-schedule");

        await TaskEndedAsync();

        await _handler.WhenGetAsync("api/servers/1/reboot-schedule", before + 1);
    }

    [Fact]
    public async Task TheLogsPage_ReadsTheLogsAgain_WhenATaskOfTheServerEnds()
    {
        _handler.SetPaginatedJsonResponse("api/servers/1/logs", new List<TaskLogDto>());
        await using var loader = await LoaderAsync();
        Render<Aetheus.Front.Components.Servers.Sections.Logs>(p => p.Add(x => x.Id, Sid).AddCascadingValue("ServerLoader", loader));
        await _handler.WhenGetAsync("api/servers/1/logs");
        var before = Reads("api/servers/1/logs");

        await TaskEndedAsync();

        await _handler.WhenGetAsync("api/servers/1/logs", before + 1);
    }

    // O-20: the lines of a task still running reach the server logs page through the server's ServerLogsChanged on
    // the scoped Server feed; the page reads its block again and shows them.
    [Fact]
    public async Task TheLogsPage_ShowsTheLinesOfARunningTask_WhenTheServerLogsChange()
    {
        _handler.SetPaginatedJsonResponse("api/servers/1/logs", new List<TaskLogDto>());
        var cut = Render<ServerLogsSection>(p => p.Add(x => x.ServerId, Sid));
        await Entities.WhenInvokedAsync("JoinEntityUpdates");
        Assert.Equal([(int)ResourceType.Server], Entities.IntArguments("JoinEntityUpdates"));
        await _handler.WhenGetAsync("api/servers/1/logs");
        _handler.SetPaginatedJsonResponse("api/servers/1/logs", new List<TaskLogDto>
        {
            new() { Id = 7, TaskId = 90, Level = TaskLogLevel.Info, Message = "building layer 3/9" }
        });

        await Entities.PushAsync(OperationalRealtimeEvents.ServerLogsChanged, Sid);

        cut.WaitForAssertion(() => Assert.Contains("building layer 3/9", cut.Markup), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task TheLogsPage_IgnoresTheLinesOfAnotherServer()
    {
        _handler.SetPaginatedJsonResponse("api/servers/1/logs", new List<TaskLogDto>());
        Render<ServerLogsSection>(p => p.Add(x => x.ServerId, Sid));
        await Entities.WhenInvokedAsync("JoinEntityUpdates");
        await _handler.WhenGetAsync("api/servers/1/logs");
        var before = Reads("api/servers/1/logs");

        await Entities.PushAsync(OperationalRealtimeEvents.ServerLogsChanged, 2);
        await Task.Delay(EntityOperationalFeed.CoalesceWindowMs + 500, Xunit.TestContext.Current.CancellationToken);

        Assert.Equal(before, Reads("api/servers/1/logs"));
    }

    // O-20: a stored host quality evaluation reaches the quality page of the server (and the page of all servers, for any
    // server) through ServerHostQualityChanged on the scoped Server feed; the page reads the grades again.
    [Fact]
    public async Task TheQualityPageOfAServer_ShowsTheNewGrade_WhenItsEvaluationIsStored()
    {
        _handler.SetJsonResponse("api/servers/host-quality", new List<ServerQualityDto> { Quality(AnalysisGrade.A) });
        _handler.SetJsonResponse("api/servers/1/host-vulnerabilities", new ServerHostVulnerabilitiesDto());
        var cut = Render<ServerQualitySection>(p => p.Add(x => x.ServerId, Sid));
        await Entities.WhenInvokedAsync("JoinEntityUpdates");
        Assert.Equal([(int)ResourceType.Server], Entities.IntArguments("JoinEntityUpdates"));
        await _handler.WhenGetAsync("api/servers/1/host-vulnerabilities");
        var before = Reads("api/servers/host-quality");
        _handler.SetJsonResponse("api/servers/host-quality", new List<ServerQualityDto> { Quality(AnalysisGrade.F) });

        await Entities.PushAsync(OperationalRealtimeEvents.ServerHostQualityChanged, Sid);

        await _handler.WhenGetAsync("api/servers/host-quality", before + 1);
        cut.WaitForAssertion(() => Assert.Equal(AnalysisGrade.F, cut.Instance.Selected?.Grade), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task TheQualityPageOfAllServers_ReadsAgain_WhenAnyServerIsEvaluated()
    {
        _handler.SetJsonResponse("api/servers/host-quality", new List<ServerQualityDto> { Quality(AnalysisGrade.A) });
        Render<ServerQualitySection>();
        await Entities.WhenInvokedAsync("JoinEntityUpdates");
        await _handler.WhenGetAsync("api/servers/host-quality");
        var before = Reads("api/servers/host-quality");

        await Entities.PushAsync(OperationalRealtimeEvents.ServerHostQualityChanged, 42);

        await _handler.WhenGetAsync("api/servers/host-quality", before + 1);
    }

    private static ServerQualityDto Quality(AnalysisGrade grade) => new()
    {
        ServerId = Sid,
        ServerName = "web-1",
        State = HostVulnerabilityWatchState.Watched,
        Grade = grade,
        MatchedAt = DateTime.UtcNow
    };
}
