// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using LogsPage = Aetheus.Front.Components.Logs.Logs;

namespace Aetheus.Front.Tests.Pages.Logs;

/// <summary>
/// The live logs page while its connection starts. Left during the start: the start resumed and joined the
/// task's group through the connection the page had disposed. Watched twice before the start completes (a
/// second click): the second call joined the group through a connection that was not started yet. Both
/// calls now wait for the one start, and the group is joined once, after it.
/// </summary>
public sealed class LogsHubStartRaceTests : BunitContext
{
    public LogsHubStartRaceTests()
    {
        var handler = BunitTestHelper.RegisterServices(this);
        handler.SetJsonResponse(HttpMethod.Get, "api/logs/task/7", new List<TaskLogDto>());
        Services.AddSingleton(sp => new GatedHubConnectionFactory(sp.GetRequiredService<AuthStateProvider>()));
        Services.AddSingleton<HubConnectionFactory>(sp => sp.GetRequiredService<GatedHubConnectionFactory>());
    }

    private GatedHubConnectionFactory Hubs => Services.GetRequiredService<GatedHubConnectionFactory>();

    // StartWatching is the click handler of the Watch button; the task is not awaited, as a click is not.
    private static Task Watch(IRenderedComponent<LogsPage> cut, int taskId) => cut.InvokeAsync(() =>
    {
        cut.Instance._taskIdFilter = taskId;
        return cut.Instance.StartWatching();
    });

    private static int Joins(GatedHubConnection connection) =>
        connection.Invoked.Count(invocation => invocation.Method == "JoinTaskGroup");

    [Fact]
    public async Task LeavingThePage_WhileTheHubStarts_JoinsNothing_AndDisposesTheConnection()
    {
        var cut = Render<LogsPage>();
        var watching = Watch(cut, 7);
        await Hubs.WhenStartingAsync(0);
        var connection = Hubs.Created[0];

        await DisposeComponentsAsync();
        connection.ReleaseStart();
        await watching;

        Assert.True(connection.Disposed);
        Assert.Equal(0, Joins(connection));
        Assert.Single(Hubs.Created);
    }

    // A1206-2: the server refuses the live stream of a task that prints secrets; the page says so and keeps working.
    [Fact]
    public async Task ARefusedTask_IsNotWatched_AndThePageSaysSo()
    {
        var cut = Render<LogsPage>();
        var watching = Watch(cut, 7);
        await Hubs.WhenStartingAsync(0);
        Hubs.Created[0].Refusal = new Microsoft.AspNetCore.SignalR.HubException("Access denied.");
        Hubs.Created[0].ReleaseStart();
        await watching;

        Assert.Contains(Services.Toasts(), toast => toast.Detail == "TaskLogUnavailable");
    }

    [Fact]
    public async Task WatchingTwice_WhileTheHubStarts_OpensOneConnection_AndJoinsOnceAfterTheStart()
    {
        var cut = Render<LogsPage>();
        var first = Watch(cut, 7);
        await Hubs.WhenStartingAsync(0);
        var second = Watch(cut, 7);
        var connection = Hubs.Created[0];

        // Read before the start completes, asserted after it: a failure leaves no click pending.
        var invokedWhileStarting = connection.Invoked;
        connection.ReleaseStart();
        await Task.WhenAll(first, second);

        // Nothing is invoked through a connection that is still starting.
        Assert.Empty(invokedWhileStarting);
        Assert.Single(Hubs.Created);
        Assert.Equal(1, Joins(connection));
        Assert.False(connection.Disposed);
    }
}
