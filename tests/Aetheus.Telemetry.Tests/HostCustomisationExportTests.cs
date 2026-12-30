// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Aetheus.Telemetry.Tests;

/// <summary>TEL-141: with the response times off, what a host adds or sets around the package changes neither what
/// stays home nor what the host itself receives.</summary>
[Collection(TelemetryEnvironmentCollection.Name)]
public sealed class HostCustomisationExportTests : IDisposable
{
    private const string PerformanceVariable = "AETHEUS_TELEMETRY_PERFORMANCE_ENABLED";
    private const string RequestLogs = "Microsoft.AspNetCore.Hosting.Diagnostics";
    private const string EndpointLogs = "Microsoft.AspNetCore.Routing.EndpointMiddleware";
    private const string MvcLogs = "Microsoft.AspNetCore.Mvc.Infrastructure.ControllerActionInvoker";
    private const string HttpLogs = "Microsoft.AspNetCore.HttpLogging.HttpLoggingMiddleware";
    private static readonly string[] TimingCategories = [RequestLogs, EndpointLogs, MvcLogs, HttpLogs];
    private static readonly TimeSpan Work = TimeSpan.FromMilliseconds(30);

    private readonly string? _enabled = Environment.GetEnvironmentVariable("AETHEUS_TELEMETRY_ENABLED");
    private readonly string? _performance = Environment.GetEnvironmentVariable(PerformanceVariable);

    public HostCustomisationExportTests()
    {
        Environment.SetEnvironmentVariable("AETHEUS_TELEMETRY_ENABLED", null);
        Environment.SetEnvironmentVariable(PerformanceVariable, null);
    }

    [Fact]
    public async Task AWrappedLogProvider_StillKeepsTheRequestTimingLogsHome()
    {
        await using var host = await StartAsync(afterPackage: services =>
        {
            var index = services.ToList().FindIndex(service => service.ServiceType == typeof(ILoggerProvider));
            var exporter = services[index];
            services[index] = ServiceDescriptor.Singleton<ILoggerProvider>(
                provider => new Wrapper((ILoggerProvider)exporter.ImplementationFactory!(provider)));
        });
        await TrafficAsync(host);

        var logs = host.Sent().Logs;

        Assert.Contains(logs, log => log is { Category: "Orders", Body: "Order read" });
        AssertNoTiming(logs);
        // Held back below Warning only.
        foreach (var category in TimingCategories)
            Assert.Contains(logs, log => log.Category == category && log.Body == "Warned");
    }

    [Fact]
    public async Task TheHostsOwnLogExporter_ReceivesEveryLog()
    {
        var received = new LogRecorder();
        await using var host = await StartAsync(services =>
            services.AddOpenTelemetry().WithLogging(logging => logging.AddProcessor(received)));
        await TrafficAsync(host);

        AssertNoTiming(host.Sent().Logs);
        foreach (var category in TimingCategories.Except([HttpLogs]))
            Assert.Contains((category, LogLevel.Information), received.Logs);
    }

    [Theory]
    [InlineData(LogLevel.None)]
    [InlineData(LogLevel.Error)]
    public async Task ACategoryTheHostSilenced_IsNotMadeMoreTalkative(LogLevel level)
    {
        await using var host = await StartAsync(services => services.AddLogging(logging =>
        {
            foreach (var category in TimingCategories)
                logging.AddFilter(category, level);
        }));
        await TrafficAsync(host);

        var logs = host.Sent().Logs;

        Assert.Contains(logs, log => log.Category == "Orders");
        Assert.DoesNotContain(logs, log => log.Body == "Warned");
        Assert.Equal(level == LogLevel.Error ? TimingCategories.Length : 0, logs.Count(log => log.Body == "Failed"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("gzip")]
    public async Task TheHostsOwnTraceExporter_ReceivesTheRealDurations_AndAetheusNone(string? compression)
    {
        const string CompressionVariable = "OTEL_EXPORTER_OTLP_COMPRESSION";
        var before = Environment.GetEnvironmentVariable(CompressionVariable);
        Environment.SetEnvironmentVariable(CompressionVariable, compression);
        try
        {
            var received = new SpanRecorder();
            await using var host = await StartAsync(services => services.AddOpenTelemetry().WithTracing(tracing =>
                tracing.AddProcessor(new SimpleActivityExportProcessor(received))));
            await TrafficAsync(host);

            var sent = host.Sent();

            // The same object, read again after Aetheus's export: a batch exporter of the host reads it that late.
            var activity = Assert.Single(received.Activities, activity => activity.DisplayName == "GET /boom");
            Assert.True(activity.Duration >= Work, $"the host's exporter reads {activity.Duration}");
            var events = activity.Events.Select(occurrence => occurrence.Timestamp).ToList();
            Assert.True(events[1] - events[0] >= Work, $"the host's exporter reads {events[1] - events[0]} between two events");
            var span = Assert.Single(sent.Spans, span => span.Name == "GET /boom");
            Assert.Equal(span.Start, span.End);
            Assert.Equal(3, span.EventTimes.Count);
            Assert.All(span.EventTimes, time => Assert.Equal(span.Start, time));
            Assert.Equal(activity.SpanId.ToHexString(), span.Id);
            Assert.Equal("yes", span.Attributes["kept"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(CompressionVariable, before);
        }
    }

    /// <summary>The environment asks for a batch every ten minutes, the host for one every tenth of a second: only a
    /// host that is listened to sees its failed span and its log leave without a flush.</summary>
    [Fact]
    public async Task TheBatchDelaysTheHostConfigures_AreKept()
    {
        string[] variables = ["OTEL_BSP_SCHEDULE_DELAY", "OTEL_BLRP_SCHEDULE_DELAY"];
        var before = variables.Select(Environment.GetEnvironmentVariable).ToList();
        foreach (var variable in variables)
            Environment.SetEnvironmentVariable(variable, "600000");
        try
        {
            await using var host = await StartAsync(services =>
            {
                services.Configure<BatchExportActivityProcessorOptions>(batch => batch.ScheduledDelayMilliseconds = 100);
                services.Configure<BatchExportLogRecordProcessorOptions>(batch => batch.ScheduledDelayMilliseconds = 100);
            });
            await TrafficAsync(host);

            var waited = Stopwatch.StartNew();
            while ((host.SentSoFar.Spans.Count == 0 || host.SentSoFar.Logs.Count == 0) && waited.Elapsed < TimeSpan.FromSeconds(20))
                await Task.Delay(50, TestContext.Current.CancellationToken);

            Assert.NotEmpty(host.SentSoFar.Logs);
            Assert.NotEmpty(host.SentSoFar.Spans);
        }
        finally
        {
            for (var index = 0; index < variables.Length; index++)
                Environment.SetEnvironmentVariable(variables[index], before[index]);
        }
    }

    [Fact]
    public async Task ARequestDurationRenamedByAViewOfTheHost_StaysHome()
    {
        await using var host = await StartAsync(services => services.AddOpenTelemetry().WithMetrics(metrics => metrics
            .AddView("http.server.request.duration", "web.time")
            .AddView("http.server.active_requests", "web.active")));
        await TrafficAsync(host);

        var names = host.Sent().Points.Select(point => point.Metric).ToHashSet();

        Assert.Contains("web.active", names);
        Assert.DoesNotContain("web.time", names);
        Assert.DoesNotContain("http.server.request.duration", names);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("AETHEUS_TELEMETRY_ENABLED", _enabled);
        Environment.SetEnvironmentVariable(PerformanceVariable, _performance);
    }

    private static void AssertNoTiming(List<OtlpWire.Log> logs)
    {
        Assert.DoesNotContain(logs, log => TimingCategories.Contains(log.Category) && log.Body is not ("Warned" or "Failed"));
        Assert.DoesNotContain(logs, log => log.Attributes.ContainsKey("ElapsedMilliseconds"));
    }

    private static Task<ExportHost> StartAsync(
        Action<IServiceCollection>? host = null, Action<IServiceCollection>? afterPackage = null) =>
        ExportHost.StartAsync(
            performance: false,
            logs: true,
            services =>
            {
                services.AddControllers().AddApplicationPart(typeof(TimedController).Assembly);
                host?.Invoke(services);
            },
            application =>
            {
                application.UseExceptionHandler(failed => failed.Run(_ => Task.CompletedTask));
                application.MapControllers();
                application.MapGet("/orders", (ILoggerFactory loggers) =>
                {
                    loggers.CreateLogger("Orders").LogInformation("Order read");
                    foreach (var category in TimingCategories)
                    {
                        loggers.CreateLogger(category).LogWarning("Warned");
                        loggers.CreateLogger(category).LogError("Failed");
                    }
                });
                application.MapGet("/boom", async (HttpContext _) =>
                {
                    Activity.Current!.SetTag("kept", "yes");
                    Activity.Current!.AddEvent(new ActivityEvent("before"));
                    await Task.Delay(Work * 1.5);
                    Activity.Current!.AddEvent(new ActivityEvent("after"));
                    Activity.Current!.AddEvent(new ActivityEvent("exception"));
                    throw new InvalidOperationException("boom");
                });
            },
            afterPackage);

    private static async Task TrafficAsync(ExportHost host)
    {
        var token = TestContext.Current.CancellationToken;
        (await host.Client.GetAsync("/orders", token)).EnsureSuccessStatusCode();
        (await host.Client.GetAsync("/timed", token)).EnsureSuccessStatusCode();
        Assert.Equal(500, (int)(await host.Client.GetAsync("/boom", token)).StatusCode);
    }

    /// <summary>What Astranya puts in front of the exported log (its <c>TelemetryLogLimit</c>): another type, under the
    /// alias of the provider it wraps.</summary>
    [ProviderAlias("OpenTelemetry")]
    private sealed class Wrapper(ILoggerProvider exporter) : ILoggerProvider, ISupportExternalScope
    {
        public ILogger CreateLogger(string categoryName) => exporter.CreateLogger(categoryName);
        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => ((ISupportExternalScope)exporter).SetScopeProvider(scopeProvider);
        public void Dispose() => exporter.Dispose();
    }

    private sealed class LogRecorder : BaseProcessor<LogRecord>
    {
        internal ConcurrentQueue<(string? Category, LogLevel Level)> Logs { get; } = new();

        public override void OnEnd(LogRecord data) => Logs.Enqueue((data.CategoryName, data.LogLevel));
    }

    private sealed class SpanRecorder : BaseExporter<Activity>
    {
        internal ConcurrentQueue<Activity> Activities { get; } = new();

        public override ExportResult Export(in Batch<Activity> batch)
        {
            foreach (var activity in batch)
                Activities.Enqueue(activity);
            return ExportResult.Success;
        }
    }
}
