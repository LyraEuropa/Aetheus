// SPDX-License-Identifier: EUPL-1.2
using LyraEuropa.Diagnostics;

namespace Aetheus.Back.Components.SystemLogs;

public static class SystemLogsModuleExtensions
{
    /// <summary>The most log text one system logs request reads: 64 MiB, four times the package's 16 MiB default,
    /// because a production day can fill a 100 MiB file and the page's window spans three days. The newest
    /// entries are kept when it is exceeded (<c>LyraLogs:MaxBytesRead</c> overrides it).</summary>
    internal const long MaxBytesRead = 64L * 1024 * 1024;

    /// <summary>The names the two sections had before the package was renamed from OmniEurope.Diagnostics. A host
    /// that still sets them (appsettings, environment variables) is read as before; the new name wins when both
    /// are set.</summary>
    internal const string FormerLogsSection = "OmniLogs";

    /// <inheritdoc cref="FormerLogsSection"/>
    internal const string FormerPerformanceSection = "OmniPerformance";

    public static IServiceCollection AddSystemLogsModule(this IServiceCollection services)
    {
        services.AddScoped<ISystemLogService, SystemLogService>();
        services.AddScoped<IDatabaseTableVolumeRepository, DatabaseTableVolumeRepository>();
        services.AddScoped<IDatabaseTableVolumeService, DatabaseTableVolumeService>();
        services.AddScoped<ISystemLogExclusionRepository, SystemLogExclusionRepository>();
        services.AddScoped<ISystemLogExclusionService, SystemLogExclusionService>();
        // LyraEuropa.Diagnostics reads the log folder Aetheus writes (Logging:FileLog:Directory): the journal
        // (list, search, open, purge) and the change signal. Its own pages are not mapped, Aetheus owns this UI.
        // The package's exclusion rules are not used either: Aetheus keeps them per organization in the database.
        // The former section names are bound first, so that the package's own binding, applied after, has the last word.
        services.AddOptions<LogsOptions>().BindConfiguration(FormerLogsSection);
        services.AddLyraLogs();
        // Defaults, applied after the LyraLogs section was bound: a value the host configured there wins.
        services.AddOptions<LogsOptions>().Configure<IConfiguration>((options, configuration) =>
        {
            if (string.IsNullOrWhiteSpace(options.Directory))
                options.Directory = LogDirectory(configuration);
            if (configuration[$"{LogsServiceCollectionExtensions.ConfigurationSection}:{nameof(LogsOptions.MaxBytesRead)}"] is null
                && configuration[$"{FormerLogsSection}:{nameof(LogsOptions.MaxBytesRead)}"] is null)
                options.MaxBytesRead = MaxBytesRead;
        });
        // Start the shared LyraEuropa.Diagnostics collector with the host so it observes the first
        // request, independently of telemetry export. Register the collector without the package
        // page because Aetheus owns this UI.
        services.AddOptions<PerformanceOptions>().BindConfiguration(FormerPerformanceSection);
        services.AddLyraPerformanceCollector(ApiPerformanceReport.Configure);
        // The system logs page follows the log files over the admin hub.
        services.AddHostedService<SystemLogChangeBroadcaster>();
        // Tells the open Performance pages when new samples arrived (coalesced, no timer poll).
        services.AddHostedService<ApiPerformanceChangeBroadcaster>();
        return services;
    }

    /// <summary>The folder the file logger writes to and the journal reads, one definition for both.</summary>
    internal static string LogDirectory(IConfiguration configuration) =>
        configuration["Logging:FileLog:Directory"] ?? Path.Combine(AppContext.BaseDirectory, "logs");
}
