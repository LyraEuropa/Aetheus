// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;

namespace Aetheus.Telemetry;

/// <summary>What of the collected telemetry is sent to Aetheus. It is applied by the exporters of this package, so it
/// holds whatever views, instrumentations or log providers the host adds, and it changes none of the objects it
/// reads, so the host's own exporters receive them as they are.</summary>
internal static class ExportedContent
{
    private const string IdentityMeter = "Microsoft.AspNetCore.Identity";
    private const string AuthenticationMeter = "Microsoft.AspNetCore.Authentication";

    /// <summary>The instruments of the sign-in meters that say nothing of the result of a password or code check.
    /// Everything else of those two meters stays in the process, an instrument of a later .NET included: by their
    /// result, their attributes or the mere fact that they were written, the others tell whether a right one was
    /// given. An instrument that a view of the host renames is not in this list, so it is not sent.</summary>
    private static readonly HashSet<string> SignInInstrumentsSent = new(StringComparer.Ordinal)
    {
        "aspnetcore.identity.user.create.duration",
        "aspnetcore.identity.user.delete.duration",
        "aspnetcore.identity.sign_in.sign_outs",
        "aspnetcore.identity.sign_in.two_factor_clients_forgotten",
        "aspnetcore.authentication.challenges",
        "aspnetcore.authentication.forbids"
    };

    /// <summary>The unit of every duration of the framework.</summary>
    private const string Seconds = "s";

    /// <summary>The meters whose durations are those of a route, a page or the policy of an endpoint. The SDK gives an
    /// exporter the name a view chose, not the one of the instrument; a view changes neither the meter nor the unit,
    /// so these two recognise a duration.</summary>
    private static readonly HashSet<string> ResponseTimeMeters = new(StringComparer.Ordinal)
    {
        "Microsoft.AspNetCore.Hosting",
        "Microsoft.AspNetCore.Components",
        "Microsoft.AspNetCore.Components.Lifecycle",
        "Microsoft.AspNetCore.RateLimiting"
    };

    /// <summary>ASP.NET Core logs how long each request, action and page took, or both ends of it, at
    /// <c>Information</c> under these categories and those below them.</summary>
    private static readonly string[] RequestTimingLogCategories =
    [
        "Microsoft.AspNetCore.Hosting.Diagnostics",
        "Microsoft.AspNetCore.Routing.EndpointMiddleware",
        "Microsoft.AspNetCore.Mvc",
        "Microsoft.AspNetCore.HttpLogging"
    ];

    /// <param name="meter">The meter of the instrument.</param>
    /// <param name="name">The name of the instrument, or the one a view of the host gave it.</param>
    /// <param name="unit">The unit of the instrument.</param>
    /// <param name="performance">Whether the response times are sent.</param>
    internal static bool IsSent(string meter, string name, string unit, bool performance)
    {
        if (meter is IdentityMeter or AuthenticationMeter)
            return SignInInstrumentsSent.Contains(name);
        return performance || unit != Seconds || !ResponseTimeMeters.Contains(meter);
    }

    /// <summary>Whether a log may time a request: one of the timing categories, below <c>Warning</c>.</summary>
    internal static bool TimesARequest(string? category, LogLevel level) =>
        level < LogLevel.Warning
        && category is not null
        && Array.Exists(RequestTimingLogCategories, timing =>
            category.StartsWith(timing, StringComparison.OrdinalIgnoreCase)
            && (category.Length == timing.Length || category[timing.Length] == '.'));

    /// <summary>A failed operation, as Aetheus reads it from the traces to build its error list.</summary>
    internal static bool IsError(Activity activity)
    {
        if (activity.Status == ActivityStatusCode.Error)
            return true;
        foreach (var occurrence in activity.Events)
        {
            if (occurrence.Name == "exception")
                return true;
        }
        return false;
    }
}

/// <summary>The stock OTLP metric exporter, given only the metrics that <see cref="ExportedContent"/> sends.</summary>
internal sealed class AetheusMetricExporter(OtlpExporterOptions options, bool performance) : OtlpMetricExporter(options)
{
    public override ExportResult Export(in Batch<Metric> metrics)
    {
        var sent = new List<Metric>();
        foreach (var metric in metrics)
        {
            if (ExportedContent.IsSent(metric.MeterName, metric.Name, metric.Unit, performance))
                sent.Add(metric);
        }
        if (sent.Count == 0)
            return ExportResult.Success;
        var batch = new Batch<Metric>(sent.ToArray(), sent.Count);
        return base.Export(in batch);
    }
}

/// <summary>The stock batch processor of the logs, for an application that sends no response times: a log that times a
/// request is not queued for Aetheus. The other processors and exporters of the host still receive it.</summary>
internal sealed class UntimedLogProcessor(
    OtlpLogExporter exporter,
    int maxQueueSize,
    int scheduledDelayMilliseconds,
    int exporterTimeoutMilliseconds,
    int maxExportBatchSize)
    : BatchLogRecordExportProcessor(
        exporter, maxQueueSize, scheduledDelayMilliseconds, exporterTimeoutMilliseconds, maxExportBatchSize)
{
    public override void OnEnd(LogRecord data)
    {
        if (!ExportedContent.TimesARequest(data.CategoryName, data.LogLevel))
            base.OnEnd(data);
    }
}

/// <summary>The trace exporter of an application that sends no response times: only the failed operations leave. Their
/// duration is removed by <see cref="SpanDurationHandler"/> from the message, never from the <see cref="Activity"/>,
/// which the host's own exporters read too.</summary>
internal sealed class ErrorOnlyTraceExporter(OtlpExporterOptions options) : OtlpTraceExporter(options)
{
    public override ExportResult Export(in Batch<Activity> activityBatch)
    {
        var errors = new List<Activity>();
        foreach (var activity in activityBatch)
        {
            if (ExportedContent.IsError(activity))
                errors.Add(activity);
        }
        if (errors.Count == 0)
            return ExportResult.Success;
        var batch = new Batch<Activity>(errors.ToArray(), errors.Count);
        return base.Export(in batch);
    }
}
