// SPDX-License-Identifier: EUPL-1.2
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Aetheus.WebAnalytics;

public static class AetheusWebAnalyticsServiceExtensions
{
    private const string EnabledEnvironmentVariable = "AETHEUS_WEB_ANALYTICS_ENABLED";

    public static IServiceCollection AddAetheusWebAnalytics(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<AetheusWebAnalyticsOptions>? configure = null)
    {
        if (services.Any(descriptor => descriptor.ServiceType == typeof(AetheusWebAnalyticsMarker)))
            return services;

        var options = ReadOptions(configuration);
        configure?.Invoke(options);
        var enabledOverride = Environment.GetEnvironmentVariable(EnabledEnvironmentVariable);
        if (bool.TryParse(enabledOverride, out var enabled))
            options.Enabled = enabled;

        options.Validate();
        services.AddSingleton<AetheusWebAnalyticsMarker>();
        services.AddSingleton(options);
        if (!options.Enabled)
        {
            // The privacy notice outlives the measurement: a site keeps it when analytics is off.
            if (options.EnablePrivacyNoticePage)
                AddPrivacyPages(services, options);
            return services;
        }

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<AnalyticsRequestRateLimiter>();
        services.AddSingleton<AnalyticsPseudonymizer>();
        services.AddSingleton<AnalyticsExportQueue>();
        services.AddHostedService<AnalyticsExportService>();
        services.AddHostedService<AnalyticsRelayHeartbeatService>();
        // The heartbeat and the exports call Aetheus every few seconds: the default HttpClient logging writes
        // four Information lines per call into the host's logs. Failures are still logged as warnings by
        // AnalyticsExportService and AnalyticsRelayHeartbeatService themselves.
        services.AddHttpClient(AnalyticsExportService.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(3))
            .RemoveAllLoggers();
        AddPrivacyPages(services, options);
        return services;
    }

    /// <summary>Only a host with an account preference writer gets Razor Pages (and with it antiforgery and
    /// DataProtection): its refusal form is a cookie-authenticated state change. Any other host serves the
    /// pages through the minimal endpoints of <see cref="PrivacyPageEndpoints"/>, which register nothing.</summary>
    private static void AddPrivacyPages(IServiceCollection services, AetheusWebAnalyticsOptions options)
    {
        if (PrivacyPageEndpoints.UsesRazorPages(options))
            services.AddRazorPages().AddApplicationPart(typeof(AetheusWebAnalyticsServiceExtensions).Assembly);
    }

    private static AetheusWebAnalyticsOptions ReadOptions(IConfiguration configuration)
    {
        var section = configuration.GetSection("Aetheus:WebAnalytics");
        return new AetheusWebAnalyticsOptions
        {
            Enabled = section.GetValue("Enabled", false),
            ApplicationId = ReadInt(
                section["ApplicationId"],
                Environment.GetEnvironmentVariable("AETHEUS_WEB_ANALYTICS_APPLICATION_ID")),
            SiteId = ReadString(section, "SiteId", "AETHEUS_WEB_ANALYTICS_SITE_ID"),
            IngestEndpoint = ReadUri(section, "IngestEndpoint", "AETHEUS_WEB_ANALYTICS_INGEST_ENDPOINT"),
            IngestKey = ReadString(section, "IngestKey", "AETHEUS_WEB_ANALYTICS_INGEST_KEY"),
            PseudonymizationKey = ReadString(
                section, "PseudonymizationKey", "AETHEUS_WEB_ANALYTICS_PSEUDONYMIZATION_KEY"),
            PseudonymizationKeyVersion = ReadInt(
                section["PseudonymizationKeyVersion"],
                Environment.GetEnvironmentVariable(
                    "AETHEUS_WEB_ANALYTICS_PSEUDONYMIZATION_KEY_VERSION"),
                1),
            ProductionOnly = section.GetValue("ProductionOnly", true),
            HonorDoNotTrack = section.GetValue("HonorDoNotTrack", true),
            EnablePrivacyPage = section.GetValue("EnablePrivacyPage", false),
            AcceptDeclaredUserId = section.GetValue("AcceptDeclaredUserId", false),
            SessionTimeoutMinutes = section.GetValue("SessionTimeoutMinutes", 30),
            DetailedRetentionDays = section.GetValue("DetailedRetentionDays", 30),
            SessionRetentionDays = section.GetValue("SessionRetentionDays", 90),
            AggregateRetentionMonths = section.GetValue("AggregateRetentionMonths", 25),
            ExportIntervalMilliseconds = section.GetValue("ExportIntervalMilliseconds", 3000),
            DisplayTimeZone = section["DisplayTimeZone"] ?? "UTC",
            ControllerName = ResolveText(
                Environment.GetEnvironmentVariable(AetheusWebAnalyticsDefaults.ControllerNameVariable),
                section["ControllerName"],
                AetheusWebAnalyticsDefaults.ControllerName),
            Contact = ResolveText(
                Environment.GetEnvironmentVariable(AetheusWebAnalyticsDefaults.ContactVariable),
                section["Contact"],
                AetheusWebAnalyticsDefaults.Contact),
            HostingDescription = ResolveText(
                Environment.GetEnvironmentVariable(AetheusWebAnalyticsDefaults.HostingDescriptionVariable),
                section["HostingDescription"],
                AetheusWebAnalyticsDefaults.HostingDescription),
            HostingProviderName = ResolveText(
                Environment.GetEnvironmentVariable(AetheusWebAnalyticsDefaults.HostingProviderNameVariable),
                section["HostingProviderName"],
                AetheusWebAnalyticsDefaults.HostingProviderName),
            HostingProviderCountry = ResolveText(
                Environment.GetEnvironmentVariable(AetheusWebAnalyticsDefaults.HostingProviderCountryVariable),
                section["HostingProviderCountry"],
                AetheusWebAnalyticsDefaults.HostingProviderCountry),
            ServerLogRetentionDays = ResolvePositiveInt(
                Environment.GetEnvironmentVariable(AetheusWebAnalyticsDefaults.ServerLogRetentionDaysVariable),
                section["ServerLogRetentionDays"],
                AetheusWebAnalyticsDefaults.ServerLogRetentionDays),
            PrivacyNoticeVersion = section["PrivacyNoticeVersion"] ?? "2026-07-23",
            EnablePrivacyNoticePage = section.GetValue("EnablePrivacyNoticePage", false),
            HostCookies = section.GetSection("HostCookies").Get<PrivacyNoticeCookie[]>() ?? [],
            PrivacyNoticeLastUpdated = section["PrivacyNoticeLastUpdated"]
                ?? AetheusWebAnalyticsDefaults.PrivacyNoticeLastUpdated,
            DeclareTechnicalTelemetry = section.GetValue("DeclareTechnicalTelemetry", false),
            ExcludedIpNetworks = section.GetSection("ExcludedIpNetworks").Get<string[]>()
                ?? section.GetSection("ExcludedIpPrefixes").Get<string[]>()
                ?? []
        };
    }

    /// <summary>The environment variable wins, then the configuration key, then the package default;
    /// an empty or blank variable means "use the default".</summary>
    internal static string ResolveText(string? environmentValue, string? configured, string packageDefault)
    {
        if (!string.IsNullOrWhiteSpace(environmentValue))
            return environmentValue.Trim();
        if (!string.IsNullOrWhiteSpace(configured))
            return configured.Trim();
        return packageDefault;
    }

    /// <summary>Same order as <see cref="ResolveText"/> for a number of days: a value that is not a
    /// positive whole number counts as absent, so the next source (then the default) applies.</summary>
    internal static int ResolvePositiveInt(string? environmentValue, string? configured, int packageDefault)
    {
        if (TryParsePositive(environmentValue, out var fromEnvironment))
            return fromEnvironment;
        if (TryParsePositive(configured, out var fromConfiguration))
            return fromConfiguration;
        return packageDefault;
    }

    private static bool TryParsePositive(string? value, out int result) =>
        int.TryParse(
            value?.Trim(),
            System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,
            out result)
        && result > 0;

    private static string ReadString(IConfiguration section, string key, string environmentVariable) =>
        section[key] ?? Environment.GetEnvironmentVariable(environmentVariable) ?? string.Empty;

    private static Uri? ReadUri(IConfiguration section, string key, string environmentVariable) =>
        Uri.TryCreate(ReadString(section, key, environmentVariable), UriKind.Absolute, out var endpoint)
            ? endpoint
            : null;

    private static int ReadInt(string? configured, string? environmentValue, int fallback = 0) =>
        int.TryParse(
            configured ?? environmentValue,
            System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,
            out var value)
            ? value
            : fallback;

    private sealed class AetheusWebAnalyticsMarker;
}
