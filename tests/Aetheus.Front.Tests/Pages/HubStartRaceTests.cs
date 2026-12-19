// SPDX-License-Identifier: EUPL-1.2
using System.Reflection;
using Aetheus.Front.Components.Servers.AgentWizard;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ProjectsPage = Aetheus.Front.Components.Projects.Projects;

namespace Aetheus.Front.Tests.Pages;

/// <summary>
/// A realtime connection that is still starting when its owner is left (a dialog closed, a wizard cancelled, a
/// page left during its first load). The owner's stop takes and clears the field and disposes the connection;
/// the start then resumed and joined through the cleared field (ArgumentNullException), or the load resumed and
/// opened a connection after DisposeAsync that nothing ever disposed.
/// </summary>
public class HubStartRaceTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public HubStartRaceTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        Services.AddSingleton(sp => new GatedHubConnectionFactory(sp.GetRequiredService<AuthStateProvider>()));
        Services.AddSingleton<HubConnectionFactory>(sp => sp.GetRequiredService<GatedHubConnectionFactory>());
    }

    private GatedHubConnectionFactory Hubs => Services.GetRequiredService<GatedHubConnectionFactory>();

    private async Task AssertNoUnhandledExceptionAsync()
    {
        var unhandled = Renderer.UnhandledException;
        var first = await Task.WhenAny(unhandled, Task.Delay(TimeSpan.FromSeconds(2), Xunit.TestContext.Current.CancellationToken));
        Assert.False(ReferenceEquals(unhandled, first), first == unhandled ? (await unhandled).ToString() : null);
    }

    [Fact]
    public async Task ContactAgentDialog_ClosedWhileTheHeartbeatHubStarts_JoinsNothing_AndProbesNothing()
    {
        _handler.SetJsonResponse("contact-agent",
            new ContactAgentResultDto { Reachable = true, LastHeartbeat = DateTime.Now, SecondsSinceLastHeartbeat = 0 });
        Render<ContactAgentDialog>(p => p
            .Add(x => x.ServerId, 42)
            .Add(x => x.ServerName, "srv-42"));
        await Hubs.WhenStartingAsync(0);
        var connection = Hubs.Created[0];

        await DisposeComponentsAsync();
        connection.ReleaseStart();

        // Before the fix the start joined through the field DisposeAsync had cleared: ArgumentNullException,
        // which no realtime catch recognises, reached the renderer.
        await AssertNoUnhandledExceptionAsync();
        Assert.True(connection.Disposed);
        Assert.DoesNotContain(connection.Invoked, invocation => invocation.Method == "JoinServerGroup");
        // The probe loop does not run for a dialog that is already closed.
        Assert.DoesNotContain(_handler.RequestsSnapshot(), request => request.Url.Contains("contact-agent", StringComparison.Ordinal));
        Assert.Single(Hubs.Created);
    }

    [Fact]
    public async Task AgentDetectionMonitor_StoppedWhileTheServersHubStarts_EndsCleanly_WithoutJoiningOrPolling()
    {
        var monitor = new AgentDetectionMonitor(
            Services.GetRequiredService<ApiClient>(),
            Services.GetRequiredService<HubConnectionFactory>(),
            NullLogger.Instance,
            () => Task.CompletedTask,
            new FakeTimeProvider());
        var start = monitor.StartAsync(null);
        await Hubs.WhenStartingAsync(0);
        var connection = Hubs.Created[0];

        await monitor.StopAsync();
        connection.ReleaseStart();

        // Before the fix the join went through the cleared field (ArgumentNullException), and its catch then
        // disposed that null field: the start failed with a NullReferenceException.
        await start;
        Assert.True(connection.Disposed);
        Assert.DoesNotContain(connection.Invoked, invocation => invocation.Method == "JoinAllServers");
        Assert.False(monitor.Listening);
        Assert.Null(monitor.HubError);
        var polling = (Task)typeof(AgentDetectionMonitor)
            .GetField("_pollingTask", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(monitor)!;
        Assert.True(polling.IsCompleted);
        Assert.Single(Hubs.Created);
    }

    [Fact]
    public async Task Projects_LeftDuringTheInitialLoad_OpensNoConnection()
    {
        var projects = new TaskCompletionSource<PaginatedResult<ProjectDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.SetAsyncJsonResponse(HttpMethod.Get, "api/projects?", _ => projects.Task);
        var cut = Render<ProjectsPage>();
        await _handler.WhenRequestedAsync(request => request.Url.Contains("api/projects?", StringComparison.Ordinal), 1, "the projects read");
        var page = cut.Instance;

        await DisposeComponentsAsync();
        projects.SetResult(new PaginatedResult<ProjectDto>
        {
            Items = [new ProjectDto { Id = 1, Name = "Demo", Status = ProjectStatus.Active, Tags = [] }],
            TotalCount = 1,
            Page = 1,
            PageSize = 1
        });

        // The load resumes after DisposeAsync: the answer is applied, then the page used to open its two hubs,
        // which nothing disposed any more.
        var applied = typeof(ProjectsPage).GetField("_projects", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await WaitUntilAsync(() => ((List<ProjectDto>)applied.GetValue(page)!).Count == 1);
        await AssertNoUnhandledExceptionAsync();

        Assert.Empty(Hubs.Created);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition())
            await Task.Delay(10, guard.Token);
    }
}
