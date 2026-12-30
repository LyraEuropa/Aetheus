// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Trace;

namespace Aetheus.Telemetry.Tests;

/// <summary>TEL-141: a trace message that cannot be read is not sent, and the host is told, without its content and not
/// once per batch.</summary>
[Collection(TelemetryEnvironmentCollection.Name)]
public sealed class UnreadableTraceNoticeTests : IDisposable
{
    private readonly string? _enabled = Environment.GetEnvironmentVariable("AETHEUS_TELEMETRY_ENABLED");
    private readonly string? _performance = Environment.GetEnvironmentVariable("AETHEUS_TELEMETRY_PERFORMANCE_ENABLED");

    public UnreadableTraceNoticeTests()
    {
        Environment.SetEnvironmentVariable("AETHEUS_TELEMETRY_ENABLED", null);
        Environment.SetEnvironmentVariable("AETHEUS_TELEMETRY_PERFORMANCE_ENABLED", null);
    }

    public static TheoryData<byte[]> UnreadableMessages => new()
    {
        "secret"u8.ToArray(),
        // A length past the end, then one past what an array can hold, then a number that never ends.
        new byte[] { 0x0A, 0x7F, 0x01 },
        new byte[] { 0x0A, 0xFF, 0xFF, 0xFF, 0xFF, 0x7F },
        new byte[] { 0x0A, 0xFF },
    };

    [Theory]
    [MemberData(nameof(UnreadableMessages))]
    public async Task AnUnreadableMessage_IsNotSent_AndIsToldOnceAnHour(byte[] message)
    {
        var time = new ManualTime();
        var logger = new RecordingLogger();
        var network = new Network();
        using var client = new HttpClient(new SpanDurationHandler(network, new UnreadableTraceNotice(time) { Logger = logger }));

        for (var batch = 0; batch < 3; batch++)
            await SendUnreadableAsync(client, message);

        Assert.Equal(0, network.Calls);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("was not sent to Aetheus", entry.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", entry.Text, StringComparison.Ordinal);
        Assert.Null(entry.Exception);

        time.Now += UnreadableTraceNotice.Period;
        await SendUnreadableAsync(client, message);
        Assert.Equal(2, logger.Entries.Count);
    }

    /// <summary>The whole path of a real export: the stock exporter, which suppresses instrumentation around it, hands
    /// <see cref="SpanDurationHandler"/> a message damaged on the way. The clock jumps two hours at each reading, so
    /// nothing but the absence of a loop keeps the number of warnings down.</summary>
    [Fact]
    public async Task AnUnreadableMessageInARealExport_SendsItsWarningToAetheus_AndDoesNotLoop()
    {
        var damaging = new Damaging();
        await using var host = await ExportHost.StartAsync(
            performance: false,
            logs: true,
            services => services.AddOpenTelemetry().WithTracing(tracing => tracing.AddProcessor(provider =>
                new BatchActivityExportProcessor(new OtlpTraceExporter(new OtlpExporterOptions
                {
                    Endpoint = new Uri("https://aetheus.invalid/v1/traces"),
                    Protocol = OtlpExportProtocol.HttpProtobuf,
                    HttpClientFactory = () =>
                    {
                        damaging.InnerHandler = new SpanDurationHandler(
                            new Network(), provider.GetRequiredService<UnreadableTraceNotice>());
                        return new HttpClient(damaging);
                    },
                })))),
            application => application.MapGet("/work", () => "done"),
            services => services.AddSingleton(new UnreadableTraceNotice(new JumpingTime())));
        (await host.Client.GetAsync("/work", TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();

        host.Sent();
        var exports = damaging.Calls;
        for (var flush = 0; flush < 5; flush++)
            host.Sent();

        Assert.True(exports > 0);
        Assert.Equal(exports, damaging.Calls);
        Assert.Equal(exports, host.SentSoFar.Logs.Count(log => log.Category == "Aetheus.Telemetry.Traces"));
        Assert.True(damaging.StillSuppressed);
    }
    public void Dispose()
    {
        Environment.SetEnvironmentVariable("AETHEUS_TELEMETRY_ENABLED", _enabled);
        Environment.SetEnvironmentVariable("AETHEUS_TELEMETRY_PERFORMANCE_ENABLED", _performance);
    }

    private static async Task SendUnreadableAsync(HttpClient client, byte[] message)
    {
        using var content = new ByteArrayContent(message);
        var error = await Record.ExceptionAsync(() =>
            client.PostAsync(new Uri("https://aetheus.invalid/v1/traces"), content, TestContext.Current.CancellationToken));
        Assert.NotNull(error);
    }

    private sealed class Network : HttpMessageHandler
    {
        internal int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    /// <summary>Damages each message, and notes whether instrumentation is still suppressed once it was refused.</summary>
    private sealed class Damaging : DelegatingHandler
    {
        internal int Calls { get; private set; }

        internal bool StillSuppressed { get; private set; } = true;

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            request.Content = new ByteArrayContent([0x0A, 0x7F]);
            try
            {
                return base.Send(request, cancellationToken);
            }
            finally
            {
                StillSuppressed &= Sdk.SuppressInstrumentation;
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Send(request, cancellationToken));
    }

    private sealed class JumpingTime : TimeProvider
    {
        private long _hours;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddHours(Interlocked.Add(ref _hours, 2));
    }

    private sealed class ManualTime : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RecordingLogger : ILogger
    {
        internal List<(LogLevel Level, string Text, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }
}
