// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Aetheus.Telemetry;

public static class AetheusTelemetryBuilderExtensions
{
    private const string EnabledEnvironmentVariable = "AETHEUS_TELEMETRY_ENABLED";
    private const string DatabaseSizeEnabledEnvironmentVariable = "AETHEUS_TELEMETRY_DATABASE_SIZE_ENABLED";
    private const string PerformanceEnabledEnvironmentVariable = "AETHEUS_TELEMETRY_PERFORMANCE_ENABLED";

    public static IServiceCollection AddAetheusTelemetry(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<AetheusTelemetryOptions>? configure = null) =>
        services.AddAetheusTelemetry(configuration, configure, transport: null);

    /// <param name="transport">The network under every export; only tests replace it, to read what really
    /// leaves.</param>
    internal static IServiceCollection AddAetheusTelemetry(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<AetheusTelemetryOptions>? configure,
        Func<HttpMessageHandler>? transport)
    {
        if (services.Any(descriptor => descriptor.ServiceType == typeof(AetheusTelemetryMarker)))
            return services;

        var options = ReadOptions(configuration);
        configure?.Invoke(options);

        var enabledOverride = Environment.GetEnvironmentVariable(EnabledEnvironmentVariable);
        if (bool.TryParse(enabledOverride, out var enabled))
            options.Enabled = enabled;
        if (bool.TryParse(Environment.GetEnvironmentVariable(DatabaseSizeEnabledEnvironmentVariable), out var databaseSize))
            options.DatabaseSize.Enabled = databaseSize;
        if (bool.TryParse(Environment.GetEnvironmentVariable(PerformanceEnabledEnvironmentVariable), out var performance))
            options.EnablePerformance = performance;

        options.Validate();
        services.AddSingleton<AetheusTelemetryMarker>();
        services.AddSingleton(options);
        var gate = new IngestRefusalGate(TimeProvider.System);

        if (!options.Enabled)
            return services;

        if (!options.EnablePerformance)
            services.AddSingleton(new UnreadableTraceNotice(TimeProvider.System));

        services.Configure<BatchExportActivityProcessorOptions>(processor =>
        {
            processor.MaxQueueSize = options.MaxExportQueueSize;
            processor.MaxExportBatchSize = options.MaxExportBatchSize;
            processor.ExporterTimeoutMilliseconds = options.ExportTimeoutMilliseconds;
        });

        var openTelemetry = services.AddOpenTelemetry().ConfigureResource(builder => builder
            .AddService(options.ApplicationName, serviceVersion: options.ApplicationVersion)
            .AddAttributes(
            [
                new KeyValuePair<string, object>("deployment.environment.name", options.EnvironmentName),
                new KeyValuePair<string, object>("aetheus.application.id", options.ApplicationId)
            ]));

        openTelemetry.WithTracing(builder =>
        {
            builder
                .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(options.TraceSampleRatio)))
                .AddProcessor(new SensitiveActivityProcessor())
                .AddAspNetCoreInstrumentation(instrumentation =>
                {
                    // Exception messages and stacks routinely contain URLs, payload values, or
                    // secrets. Error status and exception type remain observable without them.
                    instrumentation.RecordException = false;
                    instrumentation.Filter = context =>
                        !TelemetryRoutePolicy.IsExcludedPath(context.Request.Path.Value);
                });

            if (options.EnableHttpClientTracing)
                builder.AddHttpClientInstrumentation();

            if (options.EnablePerformance)
                builder.AddOtlpExporter(exporter =>
                    ConfigureExporter(exporter, options.TracesEndpoint!, options, gate, transport));
            else
                builder.AddProcessor(provider => CreateErrorOnlyTraceProcessor(provider, options, gate, transport));
        });

        // The per-route timings Aetheus shows in each application's Performance tab: measured in
        // process, exported as gauges on the same metrics pipeline, unless the host turned them off.
        if (options.EnablePerformance)
            services.AddAetheusRequestPerformanceMetrics();

        // Measure database size when the host supplies a connection.
        AddDatabaseSizeMetrics(services, options.DatabaseSize);

        // The metrics are sent at the interval of the project's « Conservation des données »
        // setting, read from Aetheus with the ingest key, instead of the fixed periodic reader.
        var metricReader = AddScheduledMetricExport(services, options, gate, transport);

        openTelemetry.WithMetrics(builder =>
        {
            builder.AddAspNetCoreInstrumentation();
            if (options.EnablePerformance)
                builder.AddMeter(RequestPerformanceMetrics.MeterName);
            if (options.DatabaseSize.Enabled)
                builder.AddMeter(DatabaseSizeMetrics.MeterName);
            if (options.EnableHttpClientTracing)
                builder.AddHttpClientInstrumentation();
            if (options.EnableRuntimeMetrics)
                builder.AddRuntimeInstrumentation();

            builder.AddReader(metricReader);
        });

        if (options.EnableLogs)
        {
            services.AddLogging(builder => builder.AddOpenTelemetry(logging =>
            {
                logging.IncludeFormattedMessage = false;
                logging.IncludeScopes = true;
                logging.ParseStateValues = true;
                if (!options.EnablePerformance)
                {
                    logging.AddProcessor(provider => CreateUntimedLogProcessor(provider, options, gate, transport));
                    return;
                }
                logging.AddOtlpExporter((exporter, processor) =>
                {
                    ConfigureExporter(exporter, options.LogsEndpoint!, options, gate, transport);
                    processor.BatchExportProcessorOptions.MaxQueueSize = options.MaxExportQueueSize;
                    processor.BatchExportProcessorOptions.MaxExportBatchSize = options.MaxExportBatchSize;
                    processor.BatchExportProcessorOptions.ExporterTimeoutMilliseconds =
                        options.ExportTimeoutMilliseconds;
                });
            }));
        }

        return services;
    }

    /// <summary>What <c>AddOtlpExporter</c> builds, behind the filter of the request timing logs. A logger filter
    /// would not do: it names a provider, which a host may wrap in its own, and it would replace the level the host
    /// chose for the category.</summary>
    private static UntimedLogProcessor CreateUntimedLogProcessor(
        IServiceProvider provider,
        AetheusTelemetryOptions options,
        IngestRefusalGate gate,
        Func<HttpMessageHandler>? transport)
    {
        var exporterOptions = provider.GetRequiredService<IOptionsFactory<OtlpExporterOptions>>()
            .Create(Options.DefaultName);
        ConfigureExporter(exporterOptions, options.LogsEndpoint!, options, gate, transport);
        var batch = provider.GetRequiredService<IOptionsMonitor<LogRecordExportProcessorOptions>>()
            .CurrentValue.BatchExportProcessorOptions;
        return new UntimedLogProcessor(
            new OtlpLogExporter(exporterOptions),
            options.MaxExportQueueSize,
            batch.ScheduledDelayMilliseconds,
            options.ExportTimeoutMilliseconds,
            options.MaxExportBatchSize);
    }

    private static BaseExportingMetricReader AddScheduledMetricExport(
        IServiceCollection services,
        AetheusTelemetryOptions options,
        IngestRefusalGate gate,
        Func<HttpMessageHandler>? transport)
    {
        var exporterOptions = new OtlpExporterOptions();
        ConfigureExporter(exporterOptions, options.MetricsEndpoint!, options, gate, transport);
        var reader = new BaseExportingMetricReader(
            new AetheusMetricExporter(exporterOptions, options.EnablePerformance));
        var schedule = MetricExportSchedule.FromEnvironment();
        services.AddSingleton(schedule);
        services.AddHostedService(provider =>
        {
            // The hosted services are all built before the host starts, hence before the first
            // export: the refusal notice has its logger by the time it can be needed.
            var loggers = provider.GetService<ILoggerFactory>();
            gate.Logger = loggers?.CreateLogger("Aetheus.Telemetry.IngestKey");
            if (provider.GetService<UnreadableTraceNotice>() is { } unreadable)
                unreadable.Logger = loggers?.CreateLogger("Aetheus.Telemetry.Traces");
            return new MetricExportScheduler(
                reader,
                schedule,
                new ServerConfigurationClient(
                    CreateExportClient(options, gate, transport?.Invoke() ?? new SocketsHttpHandler()),
                    ServerConfigurationClient.ConfigurationUriFor(options.MetricsEndpoint!),
                    options.IngestKey),
                provider.GetService<TimeProvider>() ?? TimeProvider.System,
                provider.GetService<ILogger<MetricExportScheduler>>());
        });
        return reader;
    }

    /// <summary>What <c>AddOtlpExporter</c> builds, around the exporter that keeps only the errors.</summary>
    private static BatchActivityExportProcessor CreateErrorOnlyTraceProcessor(
        IServiceProvider provider,
        AetheusTelemetryOptions options,
        IngestRefusalGate gate,
        Func<HttpMessageHandler>? transport)
    {
        var exporterOptions = new OtlpExporterOptions();
        var unreadable = provider.GetRequiredService<UnreadableTraceNotice>();
        ConfigureExporter(exporterOptions, options.TracesEndpoint!, options, gate,
            () => new SpanDurationHandler(transport?.Invoke() ?? new SocketsHttpHandler(), unreadable));
        // The handler reads the serialised message; the few failed spans leave uncompressed.
        exporterOptions.Compression = OtlpExportCompression.None;
        // The standard OTEL_BSP_* variables, the limits of this package, then what the host configured, as
        // AddOtlpExporter reads them.
        var batch = provider.GetRequiredService<IOptionsMonitor<BatchExportActivityProcessorOptions>>().CurrentValue;
        return new BatchActivityExportProcessor(
            new ErrorOnlyTraceExporter(exporterOptions),
            batch.MaxQueueSize,
            batch.ScheduledDelayMilliseconds,
            batch.ExporterTimeoutMilliseconds,
            batch.MaxExportBatchSize);
    }

    private static void AddDatabaseSizeMetrics(IServiceCollection services, DatabaseSizeOptions options)
    {
        if (!options.Enabled)
            return;
        services.AddSingleton(options);
        services.AddSingleton(provider => new DatabaseSizeMetrics(
            provider.GetRequiredService<DatabaseSizeOptions>(),
            provider.GetService<TimeProvider>() ?? TimeProvider.System,
            provider.GetService<ILogger<DatabaseSizeMetrics>>()));
        services.AddHostedService(provider => provider.GetRequiredService<DatabaseSizeMetrics>());
    }

    private static bool ReadBool(string? raw, bool fallback) =>
        bool.TryParse(raw, out var value) ? value : fallback;

    private static AetheusTelemetryOptions ReadOptions(IConfiguration configuration)
    {
        var section = configuration.GetSection("Aetheus:Telemetry");
        return new AetheusTelemetryOptions
        {
            Enabled = section.GetValue("Enabled", false),
            ApplicationName = section["ApplicationName"]
                              ?? Environment.GetEnvironmentVariable("OTEL_SERVICE_NAME")
                              ?? string.Empty,
            ApplicationVersion = section["ApplicationVersion"],
            EnvironmentName = section["EnvironmentName"] ?? "production",
            ApplicationId = ReadInt(
                section["ApplicationId"],
                Environment.GetEnvironmentVariable("AETHEUS_TELEMETRY_APPLICATION_ID")),
            MetricsEndpoint = ReadUri(
                section["MetricsEndpoint"]
                ?? Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_METRICS_ENDPOINT")),
            LogsEndpoint = ReadUri(
                section["LogsEndpoint"]
                ?? Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_LOGS_ENDPOINT")),
            TracesEndpoint = ReadUri(
                section["TracesEndpoint"]
                ?? Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT")),
            IngestKey = section["IngestKey"] ?? ReadIngestKeyFromOtlpHeaders(),
            // Logs (and the error list derived from them) stay opt-in, but the deployment must be able
            // to turn them on the same way it turns telemetry on: through an injected variable rather
            // than an appsettings edit inside the image.
            EnableLogs = ReadBool(
                section["EnableLogs"]
                ?? Environment.GetEnvironmentVariable("AETHEUS_TELEMETRY_LOGS_ENABLED"),
                false),
            EnableRuntimeMetrics = section.GetValue("EnableRuntimeMetrics", true),
            EnableHttpClientTracing = section.GetValue("EnableHttpClientTracing", true),
            EnablePerformance = section.GetValue("EnablePerformance", true),
            TraceSampleRatio = section.GetValue("TraceSampleRatio", 0.1),
            ExportTimeoutMilliseconds = section.GetValue("ExportTimeoutMilliseconds", 3000),
            MaxExportQueueSize = section.GetValue("MaxExportQueueSize", 2048),
            MaxExportBatchSize = section.GetValue("MaxExportBatchSize", 512),
            DatabaseSize = new DatabaseSizeOptions
            {
                Enabled = section.GetValue("DatabaseSize:Enabled", false),
                IntervalMinutes = section.GetValue("DatabaseSize:IntervalMinutes", DatabaseSizeOptions.DefaultIntervalMinutes),
                TopTables = section.GetValue("DatabaseSize:TopTables", DatabaseSizeOptions.DefaultTopTables)
            }
        };
    }

    private static Uri? ReadUri(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) ? uri : null;

    private static int ReadInt(string? configured, string? environmentValue) =>
        int.TryParse(
            configured ?? environmentValue,
            System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,
            out var value)
            ? value
            : 0;

    private static string ReadIngestKeyFromOtlpHeaders()
    {
        var headers = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_HEADERS");
        if (string.IsNullOrWhiteSpace(headers))
            return string.Empty;
        foreach (var pair in headers.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            if (separator > 0
                && string.Equals(
                    pair[..separator].Trim(),
                    "x-aetheus-ingest-key",
                    StringComparison.OrdinalIgnoreCase))
                return pair[(separator + 1)..].Trim();
        }
        return string.Empty;
    }

    /// <param name="innerHandler">The transport under the refusal handler; only tests replace it.</param>
    internal static void ConfigureExporter(
        OtlpExporterOptions exporter,
        Uri endpoint,
        AetheusTelemetryOptions options,
        IngestRefusalGate gate,
        Func<HttpMessageHandler>? innerHandler = null)
    {
        exporter.Endpoint = endpoint;
        exporter.Protocol = OtlpExportProtocol.HttpProtobuf;
        exporter.Headers = $"x-aetheus-ingest-key={options.IngestKey}";
        exporter.TimeoutMilliseconds = options.ExportTimeoutMilliseconds;
        // The stock exporter is kept; only its HTTP client is built here, so that a refused ingest
        // key is not sent again at every export interval.
        exporter.HttpClientFactory = () => CreateExportClient(
            options,
            gate,
            innerHandler?.Invoke() ?? new SocketsHttpHandler());
    }

    [SuppressMessage("Aetheus.Security", "SEC006",
        Justification = "A package linked into the host cannot take a factory at exporter-configuration time; each client is built once per exporter, kept for the process lifetime like the SDK's own default client, and exhausts no socket.")]
    private static HttpClient CreateExportClient(
        AetheusTelemetryOptions options,
        IngestRefusalGate gate,
        HttpMessageHandler transport) =>
        new(new IngestRefusalHandler(gate, EmitterDescription(options), transport))
        {
            Timeout = TimeSpan.FromMilliseconds(options.ExportTimeoutMilliseconds)
        };

    /// <summary>The <c>User-Agent</c> token that names this emitter in Aetheus' refusal log: package
    /// version, application name and id, limited to characters a header carries safely.</summary>
    internal static string EmitterDescription(AetheusTelemetryOptions options)
    {
        var name = new string(options.ApplicationName
            .Select(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_' ? character : '-')
            .Take(48)
            .ToArray());
        var version = typeof(AetheusTelemetryBuilderExtensions).Assembly.GetName().Version?.ToString(3) ?? "0";
        return $"Aetheus.Telemetry/{version} (service {name}; application {options.ApplicationId})";
    }

    private sealed class AetheusTelemetryMarker;
}
