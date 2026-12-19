// SPDX-License-Identifier: EUPL-1.2
using System.Net.WebSockets;
using System.Text.Json;
using Aetheus.Front.Tests.TestDoubles;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aetheus.Front.Tests.Shared;

/// <summary>
/// The realtime failures every best-effort hub start of the front catches (36 sites share
/// <see cref="ExpectedFailures.IsRealtime"/>): what is accepted is logged at Debug and the page keeps
/// working; anything else is a bug and reaches the error boundary.
/// </summary>
public sealed class ExpectedFailuresTests : BunitContext
{
    public ExpectedFailuresTests() => BunitTestHelper.RegisterServices(this);

    // Keyed by name: xUnit serializes theory data, an exception instance is not serializable.
    private static readonly Dictionary<string, Func<Exception>> Realtime = new()
    {
        ["http"] = () => new HttpRequestException("server down"),
        ["not-active"] = () => new InvalidOperationException("connection not active"),
        ["cancelled"] = () => new OperationCanceledException("left while connecting"),
        ["task-cancelled"] = () => new TaskCanceledException("start timed out"),
        ["disposed"] = () => new ObjectDisposedException("HubConnection"),
        ["hub"] = () => new HubException("join refused"),
        ["io"] = () => new IOException("transport dropped"),
        ["websocket"] = () => new WebSocketException("socket closed"),
        ["timeout"] = () => new TimeoutException("server timeout"),
        ["transport-failed"] = () => new TransportFailedException("LongPolling", "Test: the transport cannot connect", new HttpRequestException("refused")),
        ["no-transport"] = () => new NoTransportSupportedException("None of the transports supported by the client are supported by the server."),
    };

    public static TheoryData<string> RealtimeFailures() => [.. Realtime.Keys];

    [Theory]
    [MemberData(nameof(RealtimeFailures))]
    public void IsRealtime_AcceptsEachExpectedFailure(string failure) =>
        Assert.True(ExpectedFailures.IsRealtime(Realtime[failure]()), failure);

    [Theory]
    [MemberData(nameof(RealtimeFailures))]
    public void IsRealtime_AcceptsAnAggregateOfExpectedFailuresOnly(string failure) =>
        Assert.True(ExpectedFailures.IsRealtime(new AggregateException(
            new TransportFailedException("ServerSentEvents", "Test: refused"), Realtime[failure]())), failure);

    [Fact]
    public void IsRealtime_AcceptsANestedAggregateOfTransportFailures() =>
        Assert.True(ExpectedFailures.IsRealtime(new AggregateException(
            new AggregateException(new TransportFailedException("LongPolling", "Test: refused")),
            new NoTransportSupportedException("Test: none"))));

    private static readonly Dictionary<string, Func<Exception>> Bugs = new()
    {
        ["null-reference"] = () => new NullReferenceException(),
        ["argument"] = () => new ArgumentException("bad argument"),
        ["key-not-found"] = () => new KeyNotFoundException(),
        ["format"] = () => new FormatException(),
        ["json"] = () => new JsonException("unexpected payload"),
        ["empty-aggregate"] = () => new AggregateException(),
        ["transport-and-bug"] = () => new AggregateException(new TransportFailedException("LongPolling", "Test: refused"), new NullReferenceException()),
        ["nested-bug"] = () => new AggregateException(new HttpRequestException("down"), new AggregateException(new ArgumentException("bug"))),
    };

    public static TheoryData<string> GenuineBugs() => [.. Bugs.Keys];

    [Theory]
    [MemberData(nameof(GenuineBugs))]
    public void IsRealtime_RejectsAGenuineBug_EvenBesideRealtimeFailures(string failure) =>
        Assert.False(ExpectedFailures.IsRealtime(Bugs[failure]()), failure);

    /// <summary>
    /// The case of PipelineDefinitionLiveSync and the E2E of 2026-11-25: the server negotiates, then
    /// every transport fails. The real SignalR client reports it as an AggregateException of
    /// TransportFailedException, which derives from Exception only.
    /// </summary>
    [Fact]
    public async Task IsRealtime_AcceptsTheRealClientFailure_WhenEveryNegotiatedTransportFails()
    {
        var hub = TransportFailingHubs().Create("servers");
        await using var _ = hub;

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => hub.StartAsync(TestContext.Current.CancellationToken));

        var aggregate = Assert.IsType<AggregateException>(failure);
        Assert.All(aggregate.InnerExceptions, inner => Assert.IsType<TransportFailedException>(inner));
        Assert.True(ExpectedFailures.IsRealtime(failure));
    }

    [Fact]
    public async Task IsRealtime_AcceptsTheRealClientFailure_WhenTheServerOffersNoTransport()
    {
        var hub = TransportFailingHubs(offerNoTransport: true).Create("servers");
        await using var _ = hub;

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => hub.StartAsync(TestContext.Current.CancellationToken));

        Assert.IsType<NoTransportSupportedException>(failure);
        Assert.True(ExpectedFailures.IsRealtime(failure));
    }

    /// <summary>
    /// End to end through one of the 36 sites: the live feed of a server page starts on a hub whose
    /// transports all fail. The start completes (nothing reaches the error boundary) and leaves one Debug
    /// line carrying the transport failure.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServerLiveFeed_StartOnAHubWhoseTransportsFail_IsLoggedAtDebug_AndDoesNotThrow(bool offerNoTransport)
    {
        var log = new RecordingLogger();
        await using var feed = new ServerLiveFeed(TransportFailingHubs(log, offerNoTransport), (_, _) => Task.CompletedTask);

        await feed.StartAsync(4, ServerLiveFeedTriggers.Heartbeat, () => Task.CompletedTask);

        var line = Assert.Single(log.Entries, entry => entry.Exception is not null);
        Assert.Equal(LogLevel.Debug, line.Level);
        Assert.Contains("server live feed start", line.Message, StringComparison.Ordinal);
        Assert.IsType(offerNoTransport ? typeof(NoTransportSupportedException) : typeof(AggregateException), line.Exception);
    }

    private TransportFailingHubConnectionFactory TransportFailingHubs(RecordingLogger? log = null, bool offerNoTransport = false) =>
        new(Services.GetRequiredService<AuthStateProvider>(), (log ?? new RecordingLogger()).AsFactory(), offerNoTransport);
}
