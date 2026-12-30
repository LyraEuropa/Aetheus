// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Threading.RateLimiting;
using Bunit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit.Sdk;
using TestContext = Xunit.TestContext;

namespace Aetheus.Telemetry.Tests;

/// <summary>TEL-141: what leaves a real application with the performance switch off and on.</summary>
[Collection(TelemetryEnvironmentCollection.Name)]
public sealed class RouteTimingExportTests : IDisposable
{
    private const string PerformanceVariable = "AETHEUS_TELEMETRY_PERFORMANCE_ENABLED";
    private static readonly string[] RouteTimings =
    [
        "http.server.request.duration",
        "aspnetcore.components.handle_event.duration",
        "aspnetcore.components.update_parameters.duration",
        "aspnetcore.components.render_diff.duration",
        "aspnetcore.rate_limiting.request_lease.duration",
        "aspnetcore.rate_limiting.request.time_in_queue",
    ];

    private readonly ConcurrencyLimiter _oneAtATime = new(new ConcurrencyLimiterOptions { PermitLimit = 1, QueueLimit = 1 });
    private readonly TaskCompletionSource _queued = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string? _enabled = Environment.GetEnvironmentVariable("AETHEUS_TELEMETRY_ENABLED");
    private readonly string? _performance = Environment.GetEnvironmentVariable(PerformanceVariable);

    public RouteTimingExportTests()
    {
        Environment.SetEnvironmentVariable("AETHEUS_TELEMETRY_ENABLED", null);
        Environment.SetEnvironmentVariable(PerformanceVariable, null);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "false")]
    public async Task PerformanceOff_NoDurationPerRouteOrPageLeaves_AndErrorsAndHealthStillDo(bool configured, string? variable)
    {
        Environment.SetEnvironmentVariable(PerformanceVariable, variable);
        await using var host = await StartAsync(configured, logs: false);
        await TrafficAsync(host);

        var sent = host.Sent();
        var points = sent.Points;
        var names = points.Select(point => point.Metric).Distinct().Order().ToList();
        Report(sent);

        Assert.DoesNotContain(names, name => RouteTimings.Contains(name));
        Assert.DoesNotContain(names, name => name.StartsWith("aetheus.", StringComparison.Ordinal));
        Assert.Contains(names, name => name.StartsWith("dotnet.", StringComparison.Ordinal));
        Assert.Contains("kestrel.active_connections", names);
        Assert.Contains("http.server.active_requests", names);
        Assert.Contains("aspnetcore.routing.match_attempts", names);
        Assert.Contains("aspnetcore.rate_limiting.requests", names);
        Assert.Contains("aspnetcore.diagnostics.exceptions", names);
        // Only the failed calls are left of the traces, for the error list, and they say nothing of their duration:
        // the request, and the test client's call of it, which the HttpClient instrumentation sees in this process.
        var spans = sent.Spans;
        Assert.Equal(["GET", "GET /boom/{id}"], spans.Select(span => span.Name).Order(StringComparer.Ordinal));
        Assert.All(spans, span => Assert.True(span.End - span.Start <= 100, $"{span.Name} lasts {span.End - span.Start} ns"));
        Assert.All(spans, span => Assert.All(span.EventTimes, time => Assert.True(time <= span.Start)));
    }

    [Fact]
    public async Task PerformanceOn_TheRouteTimingsAndTheTracesStillLeave()
    {
        await using var host = await StartAsync(performance: true, logs: false);
        await TrafficAsync(host);

        // The export at startup built a report with no request; the gauges reuse a report for one second.
        await Task.Delay(TimeSpan.FromSeconds(1.1), TestContext.Current.CancellationToken);

        var sent = host.Sent();
        var points = sent.Points;
        Report(sent);

        Assert.Contains(points, point => point.Metric == "http.server.request.duration"
                                         && point.Attributes["http.route"] == "/accounts/{id}" && point.Count == 3);
        Assert.Contains(points, point => point.Metric == "aetheus.http.server.request.duration.p95");
        foreach (var name in RouteTimings)
            Assert.Contains(points, point => point.Metric == name);
        var spans = sent.Spans;
        Assert.Equal(3, spans.Count(span => span.Name == "GET /accounts/{id}"));
        Assert.All(spans, span => Assert.True(span.End - span.Start > 100));
    }

    [Fact]
    public async Task PerformanceOff_TheRequestTimingLogsStayHome_AndTheApplicationLogsLeave()
    {
        await using var host = await StartAsync(performance: false, logs: true);
        await TrafficAsync(host);

        var logs = host.Sent().Logs;

        Assert.Contains(logs, log => log.Category == "Orders" && log.Body == "Order {Order} read");
        Assert.DoesNotContain(logs, log => log.Category == "Microsoft.AspNetCore.Hosting.Diagnostics");
        // "Executing endpoint" then "Executed endpoint" name the route: their two instants are its duration.
        Assert.DoesNotContain(logs, log => log.Category == "Microsoft.AspNetCore.Routing.EndpointMiddleware");
        Assert.DoesNotContain(logs, log => log.Category.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal)
                                           && log.Attributes.ContainsKey("ElapsedMilliseconds"));
        Assert.DoesNotContain(logs, log => log.Category.StartsWith("Microsoft.AspNetCore.Mvc", StringComparison.Ordinal));
        // The unhandled exception is still logged.
        Assert.Contains(logs, log => log.Attributes.Values.Any(value => value.Contains("unhandled", StringComparison.Ordinal))
                                     || log.Body.Contains("unhandled", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PerformanceOn_TheRequestLogsLeaveAsBefore()
    {
        await using var host = await StartAsync(performance: true, logs: true);
        await TrafficAsync(host);

        var logs = host.Sent().Logs;
        Assert.Contains(logs, log => log.Category == "Microsoft.AspNetCore.Hosting.Diagnostics"
                                     && log.Attributes.ContainsKey("ElapsedMilliseconds"));
        Assert.Contains(logs, log => log.Category.StartsWith("Microsoft.AspNetCore.Mvc", StringComparison.Ordinal)
                                     && log.Attributes.ContainsKey("ElapsedMilliseconds"));
    }

    public void Dispose()
    {
        _oneAtATime.Dispose();
        Environment.SetEnvironmentVariable("AETHEUS_TELEMETRY_ENABLED", _enabled);
        Environment.SetEnvironmentVariable(PerformanceVariable, _performance);
    }

    private static void Report(ExportHost.Capture sent)
    {
        var output = TestContext.Current.TestOutputHelper!;
        foreach (var metric in sent.Points.GroupBy(point => (point.Meter, point.Metric)).OrderBy(group => group.Key))
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{metric.Key.Meter} | {metric.Key.Metric} | {string.Join(',', metric.SelectMany(point => point.Attributes.Keys).Distinct().Order())}"));
        output.WriteLine("spans: " + string.Join("; ", sent.Spans.Select(span => $"{span.Name} {span.End - span.Start}ns")));
    }

    private Task<ExportHost> StartAsync(bool performance, bool logs) => ExportHost.StartAsync(
        performance,
        logs,
        services =>
        {
            services.AddRazorComponents();
            services.AddControllers().AddApplicationPart(typeof(TimedController).Assembly);
            services.AddRateLimiter(options => options
                .AddPolicy("orders", _ => RateLimitPartition.GetConcurrencyLimiter("all",
                    _ => new ConcurrencyLimiterOptions { PermitLimit = 10 }))
                .AddPolicy("one", _ => RateLimitPartition.Get<string>("one", _ => _oneAtATime)));
        },
        application =>
        {
            application.UseExceptionHandler(failed => failed.Run(_ => Task.CompletedTask));
            application.UseRouting();
            application.UseRateLimiter();
            application.MapGet("/accounts/{id}", (int id, ILoggerFactory loggers) =>
            {
                loggers.CreateLogger("Orders").LogInformation("Order {Order} read", id);
                return Results.Ok();
            }).RequireRateLimiting("orders");
            application.MapGet("/boom/{id}", IResult (int id) => throw new InvalidOperationException($"boom {id}"));
            application.MapGet("/page", () => new RazorComponentResult<Page>());
            application.MapGet("/queue", () => _queued.Task).RequireRateLimiting("one");
            application.MapControllers();
        });

    private async Task TrafficAsync(ExportHost host)
    {
        var token = TestContext.Current.CancellationToken;
        for (var id = 1; id <= 3; id++)
            (await host.Client.GetAsync($"/accounts/{id}", token)).EnsureSuccessStatusCode();
        (await host.Client.GetAsync("/page", token)).EnsureSuccessStatusCode();
        await ClickAsync(host);
        (await host.Client.GetAsync("/timed", token)).EnsureSuccessStatusCode();
        await QueueAsync(host);
        Assert.Equal(500, (int)(await host.Client.GetAsync("/boom/7", token)).StatusCode);
    }

    /// <summary>A click handled by a component. bUnit stands in for the browser and its circuit; the renderer that
    /// dispatches and times the event, and its instrument, are those of the framework, in this same process.</summary>
    private static async Task ClickAsync(ExportHost host)
    {
        await using var browser = new BunitContext();
        browser.Services.AddFallbackServiceProvider(host.Services);
        await browser.Render<Page>().Find("button").ClickAsync();
    }

    /// <summary>Two requests of a policy that lets one through: the second leaves the queue when the first ends.</summary>
    private async Task QueueAsync(ExportHost host)
    {
        var token = TestContext.Current.CancellationToken;
        var both = Task.WhenAll(host.Client.GetAsync("/queue", token), host.Client.GetAsync("/queue", token));
        while (_oneAtATime.GetStatistics()!.CurrentQueuedCount == 0)
            await Task.Delay(10, token);
        _queued.SetResult();
        Assert.All(await both, response => response.EnsureSuccessStatusCode());
    }

    private sealed class Page : ComponentBase
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "button");
            builder.AddAttribute(1, "onclick", EventCallback.Factory.Create(this, () => { }));
            builder.CloseElement();
        }
    }
}

/// <summary>MVC finds only public top-level controllers.</summary>
public sealed class TimedController : ControllerBase
{
    [HttpGet("timed")]
    public IActionResult Get() => Ok();
}
