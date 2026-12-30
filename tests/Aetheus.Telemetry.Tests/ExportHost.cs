// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Aetheus.Telemetry.Tests;

/// <summary>A real application on Kestrel with the package registered as a host does it; only the network under the
/// exporters is replaced, so that <see cref="Sent"/> holds the exact bytes that would have left.</summary>
internal sealed class ExportHost(WebApplication application, ExportHost.Capture capture) : IAsyncDisposable
{
    private readonly Capture _capture = capture;

    internal IServiceProvider Services => application.Services;

    internal HttpClient Client { get; } = new()
    {
        BaseAddress = new Uri(application.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.First()),
    };

    internal static async Task<ExportHost> StartAsync(
        bool performance,
        bool logs,
        Action<IServiceCollection> services,
        Action<WebApplication> map,
        Action<IServiceCollection>? afterPackage = null)
    {
        var capture = new Capture();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        services(builder.Services);
        builder.Services.AddAetheusTelemetry(Configuration(performance, logs), configure: null, () => new Handler(capture));
        afterPackage?.Invoke(builder.Services);
        var application = builder.Build();
        map(application);
        await application.StartAsync(TestContext.Current.CancellationToken);
        return new ExportHost(application, capture);
    }

    /// <summary>What was sent so far, without a flush.</summary>
    internal Capture SentSoFar => _capture;

    /// <summary>Flushes the three signals and returns what was sent.</summary>
    internal Capture Sent()
    {
        var provider = application.Services;
        Assert.True(provider.GetRequiredService<MeterProvider>().ForceFlush(10_000));
        Assert.True(provider.GetRequiredService<TracerProvider>().ForceFlush(10_000));
        provider.GetService<LoggerProvider>()?.ForceFlush(10_000);
        return _capture;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await application.StopAsync(TestContext.Current.CancellationToken);
        await application.DisposeAsync();
    }

    private static IConfiguration Configuration(bool performance, bool logs) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aetheus:Telemetry:Enabled"] = "true",
            ["Aetheus:Telemetry:ApplicationName"] = "export-test",
            ["Aetheus:Telemetry:ApplicationId"] = "42",
            ["Aetheus:Telemetry:MetricsEndpoint"] = "https://aetheus.invalid/api/ingest/otlp/v1/metrics",
            ["Aetheus:Telemetry:LogsEndpoint"] = "https://aetheus.invalid/api/ingest/otlp/v1/logs",
            ["Aetheus:Telemetry:TracesEndpoint"] = "https://aetheus.invalid/api/ingest/otlp/v1/traces",
            ["Aetheus:Telemetry:IngestKey"] = "secret",
            ["Aetheus:Telemetry:TraceSampleRatio"] = "1",
            ["Aetheus:Telemetry:EnableLogs"] = logs ? "true" : "false",
            ["Aetheus:Telemetry:EnablePerformance"] = performance ? "true" : "false",
        }).Build();

    internal sealed class Capture
    {
        internal ConcurrentQueue<(string Path, byte[] Body)> Requests { get; } = new();

        internal List<OtlpWire.Point> Points => Bodies("/metrics").SelectMany(OtlpWire.Metrics).ToList();

        internal List<OtlpWire.Span> Spans => Bodies("/traces").SelectMany(OtlpWire.Spans).ToList();

        internal List<OtlpWire.Log> Logs => Bodies("/logs").SelectMany(OtlpWire.Logs).ToList();

        private IEnumerable<byte[]> Bodies(string signal) =>
            Requests.Where(request => request.Path.EndsWith(signal, StringComparison.Ordinal)).Select(request => request.Body);
    }

    private sealed class Handler(Capture capture) : HttpMessageHandler
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // The configuration reads of the metric scheduler have no body: an older Aetheus answers 404.
            if (request.Method != HttpMethod.Post)
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            using var body = new MemoryStream();
            request.Content!.CopyTo(body, context: null, cancellationToken);
            capture.Requests.Enqueue((request.RequestUri!.AbsolutePath, body.ToArray()));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Send(request, cancellationToken));
    }
}
