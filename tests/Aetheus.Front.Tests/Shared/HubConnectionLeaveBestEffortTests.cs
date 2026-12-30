// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Tests.Services;
using Aetheus.Front.Tests.TestDoubles;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;

namespace Aetheus.Front.Tests.Shared;

/// <summary>
/// Leaving a hub group while a page is disposed: a connection that is not (or no longer) active loses its
/// groups anyway, so that failure leaves a Debug line on the factory's realtime logger; a genuine bug still
/// propagates.
/// </summary>
public sealed class HubConnectionLeaveBestEffortTests
{
    [Fact]
    public async Task Leave_OnAConnectionThatIsNotActive_IsLoggedAtDebug_AndDoesNotThrow()
    {
        var log = new RecordingLogger();
        var hub = new HubConnectionBuilder().WithUrl("http://127.0.0.1:1/hubs/servers").Build();
        await using var _ = hub;
        using var status = new RealtimeSyncStatus(TimeProvider.System);
        hub.ReportCatchUpTo(status, log);

        await hub.LeaveBestEffortAsync("LeaveAllServers");

        var line = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Debug, line.Level);
        Assert.IsType<InvalidOperationException>(line.Exception);
        Assert.Contains("LeaveAllServers", line.Message, StringComparison.Ordinal);
    }

    /// <summary>A call on a connection still opening waits for the end of its start: the page left meanwhile
    /// disposed it only once the server had answered or timed out (two minutes).</summary>
    [Fact]
    public async Task Leave_WhileTheConnectionOpens_DoesNotWaitForItsStart()
    {
        var log = new RecordingLogger();
        using var loggers = log.AsFactory();
        var auth = new AuthStateProvider(new FakeJsRuntime(), Microsoft.Extensions.Logging.Abstractions.NullLogger<AuthStateProvider>.Instance);
        var hubs = new HeldTransportHubConnectionFactory(auth, loggers);
        var hub = hubs.Create("servers");
        var start = hub.StartAsync(TestContext.Current.CancellationToken);
        await HangGuard.AwaitAsync(hubs.WhenOpeningAsync(), "the connection opening");

        await hub.LeaveBestEffortAsync("LeaveAllServers");

        Assert.False(start.IsCompleted);
        await hub.DisposeAsync();
        await Assert.ThrowsAsync<AggregateException>(() => start);
    }

    [Fact]
    public async Task Leave_ThatFailsWithAGenuineBug_Propagates()
    {
        await using var hub = new SilentHubConnection(refuseJoin: false, joinFailure: new ArgumentException("bad group"));

        await Assert.ThrowsAsync<ArgumentException>(() => hub.LeaveBestEffortAsync("LeaveEntityUpdates", 3));
        Assert.Equal(["LeaveEntityUpdates"], hub.Invoked);
    }

    [Fact]
    public async Task Leave_ThatSucceeds_InvokesTheMethodWithItsArguments_AndLogsNothing()
    {
        await using var hub = new SilentHubConnection(refuseJoin: false);

        await hub.LeaveBestEffortAsync("LeaveServerGroup", 4);

        Assert.Equal(["LeaveServerGroup"], hub.Invoked);
    }
}
