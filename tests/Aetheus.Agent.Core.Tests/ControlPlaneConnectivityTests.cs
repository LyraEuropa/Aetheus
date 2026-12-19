// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Aetheus.Agent.Core.Configuration;
using Aetheus.Agent.Core.Extensions;
using Aetheus.Agent.Core.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace Aetheus.Agent.Core.Tests;

// 2026-12-05: the Windows agent pointed at a stopped local control plane wrote about one Error (Polly OnRetry, full
// stack) and one Warning (AppProbeWorker) per second. An unreachable control plane is an expected state: said once
// when it starts and once when it ends; a server that answers with an error still logs as before.
public class ControlPlaneConnectivityTests
{
    private const string ServerUrl = "http://localhost:5401";

    private static HttpRequestException ConnectionRefused() =>
        new(HttpRequestError.ConnectionError, "No connection could be made because the target machine actively refused it. (localhost:5401)");

    private static (ControlPlaneConnectivity Tracker, LogRecorder Logs, FakeTimeProvider Time) CreateTracker()
    {
        var logs = new LogRecorder();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 19, 0, 0, TimeSpan.Zero));
        var tracker = new ControlPlaneConnectivity(
            time, Options.Create(new AetheusAgentOptions { ServerUrl = ServerUrl }), logs.CreateLogger<ControlPlaneConnectivity>());
        return (tracker, logs, time);
    }

    [Fact]
    public void ManyUnreachableFailures_LogOneWarningWithoutStack_AndRecoveryOneInformationWithTheOutage()
    {
        var (tracker, logs, time) = CreateTracker();

        for (var attempt = 0; attempt < 50; attempt++)
        {
            tracker.ReportUnreachable(ConnectionRefused());
            time.Advance(TimeSpan.FromSeconds(1));
        }

        var warning = Assert.Single(logs.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Null(warning.Exception);
        Assert.Contains(ServerUrl, warning.Message, StringComparison.Ordinal);
        Assert.Contains("actively refused", warning.Message, StringComparison.Ordinal);
        Assert.False(tracker.IsReachable);

        tracker.ReportAnswered();
        tracker.ReportAnswered();

        Assert.Equal(2, logs.Entries.Count);
        var recovery = logs.Entries[1];
        Assert.Equal(LogLevel.Information, recovery.Level);
        Assert.Contains(ServerUrl, recovery.Message, StringComparison.Ordinal);
        Assert.Contains("00:00:50", recovery.Message, StringComparison.Ordinal);
        Assert.True(tracker.IsReachable);
    }

    [Fact]
    public void AnsweredWhileReachable_LogsNothing()
    {
        var (tracker, logs, _) = CreateTracker();

        tracker.ReportAnswered();

        Assert.Empty(logs.Entries);
    }

    public static TheoryData<Exception, bool> Failures() => new()
    {
        { ConnectionRefused(), true },
        { new HttpRequestException(HttpRequestError.NameResolutionError, "No such host is known."), true },
        { new TimeoutRejectedException("The operation didn't complete within the allowed timeout."), true },
        { new BrokenCircuitException("The circuit is now open.", ConnectionRefused()), true },
        { new HttpRequestException("HTTP 500 Internal Server Error - GET /api/x: boom", null, HttpStatusCode.InternalServerError), false },
        { new HttpRequestException("HTTP 401 Unauthorized - POST /api/servers/18/heartbeat: <empty>", null, HttpStatusCode.Unauthorized), false },
        { new HttpRequestException(HttpRequestError.SecureConnectionError, "The SSL connection could not be established."), false },
        { new BrokenCircuitException("The circuit is now open."), false },
        { new JsonException("The JSON value could not be converted."), false },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void IsUnreachable_OnlyForAControlPlaneThatDidNotAnswer(Exception failure, bool unreachable) =>
        Assert.Equal(unreachable, ControlPlaneConnectivity.IsUnreachable(failure));

    // The real client, real resilience pipeline and a real refused connection: the per-attempt Polly events are not
    // logged at Warning or Error, and the outage is said once.
    [Fact]
    public async Task RealClient_RefusedConnection_NoPollyWarningOrError_OneConnectivityWarning()
    {
        // A port bound but never listening refuses connections, without opening a listener (no firewall prompt).
        using var reserved = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        reserved.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var closedPort = ((IPEndPoint)reserved.LocalEndPoint!).Port;

        var logs = new LogRecorder();
        using var provider = BuildAgentServices($"http://127.0.0.1:{closedPort}", logs, configureClient: null);
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(ControlPlaneResilienceTelemetry.ClientName);

        for (var request = 0; request < 2; request++)
        {
            var failure = await Assert.ThrowsAnyAsync<Exception>(() =>
                client.GetAsync("api/appmonitoring/agent/probes", TestContext.Current.CancellationToken));
            Assert.True(ControlPlaneConnectivity.IsUnreachable(failure), failure.ToString());
        }

        Assert.DoesNotContain(logs.Entries, e => e.Category.StartsWith("Polly", StringComparison.Ordinal) && e.Level >= LogLevel.Warning);
        Assert.Contains(logs.Entries, e => e.Category.StartsWith("Polly", StringComparison.Ordinal) && e.Level == LogLevel.Debug);
        var warning = Assert.Single(logs.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Equal(typeof(ControlPlaneConnectivity).FullName, warning.Category);
        Assert.Null(warning.Exception);
    }

    // A server that answers with a 500 is not an outage: Polly still warns per retry as before, and the first
    // answer after an outage ends it with one Information line.
    [Fact]
    public async Task RealPipeline_RefusedThenServerError_EndsTheOutage_AndThe500RetriesStillWarn()
    {
        var refuse = true;
        var primary = new ScriptedHandler(_ => refuse
            ? throw ConnectionRefused()
            : new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("boom") });
        var logs = new LogRecorder();
        using var provider = BuildAgentServices(ServerUrl, logs, builder => builder.ConfigurePrimaryHttpMessageHandler(() => primary));
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(ControlPlaneResilienceTelemetry.ClientName);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("api/x", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("api/x", TestContext.Current.CancellationToken));
        Assert.Single(logs.Entries, e => e.Level >= LogLevel.Warning);
        logs.Clear();

        refuse = false;
        using var response = await client.GetAsync("api/x", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains(logs.Entries, e => e.Category.StartsWith("Polly", StringComparison.Ordinal) && e.Level >= LogLevel.Warning);
        var recovery = Assert.Single(logs.Entries, e => e.Category == typeof(ControlPlaneConnectivity).FullName);
        Assert.Equal(LogLevel.Information, recovery.Level);
        Assert.Contains("reachable again", recovery.Message, StringComparison.Ordinal);
    }

    private static ServiceProvider BuildAgentServices(
        string serverUrl, LogRecorder logs, Action<IHttpClientBuilder>? configureClient)
    {
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        services.AddAgentCore(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aetheus:ServerUrl"] = serverUrl,
            ["Aetheus:WorkDirectory"] = Path.GetTempPath()
        }).Build());
        // Keep the real pipeline, without its backoff, so the test does not wait seconds between attempts.
        services.PostConfigure<HttpStandardResilienceOptions>(ControlPlaneResilienceTelemetry.PipelineName, options =>
        {
            options.Retry.Delay = TimeSpan.Zero;
            options.Retry.MaxRetryAttempts = 1;
        });
        configureClient?.Invoke(services.AddHttpClient(ControlPlaneResilienceTelemetry.ClientName));
        return services.BuildServiceProvider();
    }

    private sealed class ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}

internal sealed record RecordedLog(string Category, LogLevel Level, string Message, Exception? Exception);

/// <summary>Records every log line with its category, for tests that assert what an agent writes.</summary>
internal sealed class LogRecorder : ILoggerProvider
{
    private readonly ConcurrentQueue<RecordedLog> _entries = new();

    public IReadOnlyList<RecordedLog> Entries => [.. _entries];

    public void Clear() => _entries.Clear();

    public ILogger CreateLogger(string categoryName) => new CategoryLogger(this, categoryName);

    public ILogger<T> CreateLogger<T>() => new TypedLogger<T>(new CategoryLogger(this, typeof(T).FullName!));

    public void Dispose()
    {
    }

    private sealed class CategoryLogger(LogRecorder recorder, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            recorder._entries.Enqueue(new RecordedLog(category, logLevel, formatter(state, exception), exception));
    }

    private sealed class TypedLogger<T>(ILogger inner) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => inner.Log(logLevel, eventId, state, exception, formatter);
    }
}
