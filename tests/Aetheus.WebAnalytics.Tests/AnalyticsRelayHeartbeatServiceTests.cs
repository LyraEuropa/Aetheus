// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Aetheus.WebAnalytics.Tests;

/// <summary>O-14: the relay tells Aetheus it is alive every five minutes, with the event export's ingest key
/// and HTTPS endpoint, so a healthy site nobody visits is shown online with 0 visitors.</summary>
public sealed class AnalyticsRelayHeartbeatServiceTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 28, 21, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Schedule_FirstHeartbeatWithinTheJitter_ThenOneEveryInterval_DrivenByTheTimeProvider()
    {
        var time = new CountingTime(Start);
        var handler = new HeartbeatHandler(HttpStatusCode.NoContent, time);
        using var client = new HttpClient(handler);
        var service = Service(client, Options(), time, jitter: _ => TimeSpan.Zero);

        await service.StartAsync(TestContext.Current.CancellationToken);
        // Zero jitter: the first leaves MaximumJitter after the start, the next one Interval later.
        await ExpectHeartbeatAfterAsync(time, handler, 1, AnalyticsRelayHeartbeatService.MaximumJitter);
        await ExpectHeartbeatAfterAsync(time, handler, 2, AnalyticsRelayHeartbeatService.Interval);
        await service.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(Start + AnalyticsRelayHeartbeatService.MaximumJitter, handler.Requests[0].At);
        Assert.Equal(AnalyticsRelayHeartbeatService.Interval, handler.Requests[1].At - handler.Requests[0].At);
    }

    [Fact]
    public async Task Schedule_TheJitterShiftsEachHeartbeat()
    {
        var time = new CountingTime(Start);
        var handler = new HeartbeatHandler(HttpStatusCode.NoContent, time);
        using var client = new HttpClient(handler);
        var service = Service(client, Options(), time, jitter: maximum => -maximum);

        await service.StartAsync(TestContext.Current.CancellationToken);
        // The largest negative shift sends the first one at once and the next one 4 min 30 s later.
        await WaitForAsync(() => handler.Requests.Count == 1);
        await ExpectHeartbeatAfterAsync(time, handler, 2,
            AnalyticsRelayHeartbeatService.Interval - AnalyticsRelayHeartbeatService.MaximumJitter, timers: 1);
        await service.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(Start, handler.Requests[0].At);
        Assert.Equal(AnalyticsRelayHeartbeatService.Interval - AnalyticsRelayHeartbeatService.MaximumJitter,
            handler.Requests[1].At - handler.Requests[0].At);
    }

    [Fact]
    public async Task Send_PostsTheApplicationId_WithTheIngestKey_ToTheHeartbeatNextToTheEventEndpoint()
    {
        var handler = new HeartbeatHandler(HttpStatusCode.NoContent, TimeProvider.System);
        using var client = new HttpClient(handler);
        var service = Service(client, Options(), TimeProvider.System);

        Assert.True(await service.SendAsync(TestContext.Current.CancellationToken));

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://aetheus.example/api/ingest/web-analytics/v1/heartbeat", request.Uri);
        Assert.Equal("relay-key", request.IngestKey);
        Assert.Contains("\"applicationId\":7", request.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("relay-key", request.Body, StringComparison.Ordinal);
        Assert.StartsWith("Aetheus.WebAnalytics/", request.UserAgent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Send_NeverPostsOverPlainHttp()
    {
        var handler = new HeartbeatHandler(HttpStatusCode.NoContent, TimeProvider.System);
        using var client = new HttpClient(handler);
        var options = Options();
        options.IngestEndpoint = new Uri("http://aetheus.example/api/ingest/web-analytics/v1/events");
        var service = Service(client, options, TimeProvider.System);

        Assert.False(await service.SendAsync(TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("https://aetheus.example/api/ingest/web-analytics/v1/events", "https://aetheus.example/api/ingest/web-analytics/v1/heartbeat")]
    [InlineData("https://aetheus.example/base/api/ingest/web-analytics/v1/events", "https://aetheus.example/base/api/ingest/web-analytics/v1/heartbeat")]
    [InlineData("http://aetheus.example/api/ingest/web-analytics/v1/events", null)]
    [InlineData("https://aetheus.example/api/ingest/web-analytics/v1/collect", null)]
    public void ResolveEndpoint_IsTheHeartbeatBesideAnHttpsEventEndpoint_OrNothing(string events, string? expected)
    {
        Assert.Equal(expected, AnalyticsRelayHeartbeatService.ResolveEndpoint(new Uri(events))?.ToString());
    }

    [Fact]
    public async Task Send_ARefusedKey_SuspendsTheHeartbeats_LikeTheExports()
    {
        var time = new FakeTimeProvider(Start);
        var handler = new HeartbeatHandler(HttpStatusCode.Unauthorized, time);
        using var client = new HttpClient(handler);
        var service = Service(client, Options(), time);

        Assert.False(await service.SendAsync(TestContext.Current.CancellationToken));
        Assert.False(await service.SendAsync(TestContext.Current.CancellationToken));
        Assert.Single(handler.Requests);

        time.Advance(AnalyticsIngestRefusal.Backoff);
        Assert.False(await service.SendAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task OutsideProduction_WithProductionOnly_NoHeartbeatIsSent()
    {
        var time = new CountingTime(Start);
        var handler = new HeartbeatHandler(HttpStatusCode.NoContent, time);
        using var client = new HttpClient(handler);
        var service = Service(client, Options(), time, environment: Environments.Development);

        await service.StartAsync(TestContext.Current.CancellationToken);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromMinutes(11));
        await service.StopAsync(TestContext.Current.CancellationToken);

        Assert.Empty(handler.Requests);
        Assert.Equal(0, time.TimersCreated);
    }

    private static AetheusWebAnalyticsOptions Options() => new()
    {
        Enabled = true,
        ApplicationId = 7,
        SiteId = "portfolio",
        IngestEndpoint = new Uri("https://aetheus.example/api/ingest/web-analytics/v1/events"),
        IngestKey = "relay-key"
    };

    private static AnalyticsRelayHeartbeatService Service(
        HttpClient client,
        AetheusWebAnalyticsOptions options,
        TimeProvider time,
        Func<TimeSpan, TimeSpan>? jitter = null,
        string environment = "Production") =>
        new(new AnalyticsHttpClientFactory(client),
            options,
            new Host(environment),
            NullLogger<AnalyticsRelayHeartbeatService>.Instance,
            time,
            jitter);

    /// <summary>Waits until the service armed its <paramref name="heartbeat"/>-th delay, checks that nothing
    /// leaves one second before <paramref name="delay"/> has passed, then that the heartbeat leaves on time.
    /// The clock only moves while the service waits, so each request records its exact due time.</summary>
    private static async Task ExpectHeartbeatAfterAsync(
        CountingTime time, HeartbeatHandler handler, int heartbeat, TimeSpan delay, int? timers = null)
    {
        await WaitForAsync(() => time.TimersCreated >= (timers ?? heartbeat));
        time.Advance(delay - TimeSpan.FromSeconds(1));
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(heartbeat - 1, handler.Requests.Count);
        time.Advance(TimeSpan.FromSeconds(1));
        await WaitForAsync(() => handler.Requests.Count == heartbeat);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The relay heartbeat service did not reach the expected step.");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>A fake clock that counts the timers armed on it (one per heartbeat delay).</summary>
    private sealed class CountingTime(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private int _timers;

        public int TimersCreated => Volatile.Read(ref _timers);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // Counted once armed: the test moves the clock only after the due time is fixed.
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref _timers);
            return timer;
        }
    }

    private sealed record HeartbeatRequest(DateTimeOffset At, string Uri, string? IngestKey, string UserAgent, string Body);

    private sealed class HeartbeatHandler(HttpStatusCode status, TimeProvider time) : HttpMessageHandler
    {
        private readonly List<HeartbeatRequest> _requests = [];

        public IReadOnlyList<HeartbeatRequest> Requests
        {
            get
            {
                lock (_requests)
                    return [.. _requests];
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var at = time.GetUtcNow();
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (_requests)
                _requests.Add(new HeartbeatRequest(
                    at,
                    request.RequestUri!.ToString(),
                    request.Headers.TryGetValues("x-aetheus-ingest-key", out var keys) ? keys.Single() : null,
                    request.Headers.UserAgent.ToString(),
                    body));
            return new HttpResponseMessage(status);
        }
    }

    private sealed class Host(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "relay-tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
