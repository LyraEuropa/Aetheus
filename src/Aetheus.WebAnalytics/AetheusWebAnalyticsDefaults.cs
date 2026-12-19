// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.WebAnalytics;

/// <summary>The single place that holds the values the information pages fall back to. The texts are
/// empty until the owner provides the real ones: an empty resolved value keeps the page that needs it
/// unserved and is reported once at startup (see <see cref="AetheusWebAnalyticsOptions"/>).</summary>
public static class AetheusWebAnalyticsDefaults
{
    /// <summary>Environment variable that overrides <see cref="ControllerName"/>.</summary>
    public const string ControllerNameVariable = "AETHEUS_WEB_ANALYTICS_CONTROLLER_NAME";

    /// <summary>Environment variable that overrides <see cref="Contact"/>.</summary>
    public const string ContactVariable = "AETHEUS_WEB_ANALYTICS_CONTACT";

    /// <summary>Environment variable that overrides <see cref="HostingDescription"/>.</summary>
    public const string HostingDescriptionVariable = "AETHEUS_WEB_ANALYTICS_HOSTING_DESCRIPTION";

    /// <summary>Environment variable that overrides <see cref="HostingProviderName"/>.</summary>
    public const string HostingProviderNameVariable = "AETHEUS_WEB_ANALYTICS_HOSTING_PROVIDER_NAME";

    /// <summary>Environment variable that overrides <see cref="HostingProviderCountry"/>.</summary>
    public const string HostingProviderCountryVariable = "AETHEUS_WEB_ANALYTICS_HOSTING_PROVIDER_COUNTRY";

    /// <summary>Environment variable that overrides <see cref="ServerLogRetentionDays"/>.</summary>
    public const string ServerLogRetentionDaysVariable = "AETHEUS_WEB_ANALYTICS_SERVER_LOG_RETENTION_DAYS";

    /// <summary>Default data controller (responsable). To be provided by the owner: empty today.</summary>
    public const string ControllerName = "";

    /// <summary>Default contact address. To be provided by the owner: empty today.</summary>
    public const string Contact = "";

    /// <summary>Default hosting provider (hébergeur), shown for the audience measurement and, when
    /// declared, for the technical telemetry. To be provided by the owner: empty today. When it stays
    /// empty, the audience-measurement page shows <see cref="HostingProviderName"/> instead.</summary>
    public const string HostingDescription = "";

    /// <summary>Default legal name of the hosting provider, shown as recipient on the privacy notice.
    /// To be provided by the owner: empty today.</summary>
    public const string HostingProviderName = "";

    /// <summary>Default country of the hosting provider, an ISO 3166-1 alpha-2 code (<c>FR</c>,
    /// <c>DE</c>...). It decides whether the privacy notice states a transfer outside the European
    /// Economic Area. To be provided by the owner: empty today.</summary>
    public const string HostingProviderCountry = "";

    /// <summary>Default retention of the web server access logs, in days. Aetheus writes the Apache
    /// vhost access and error logs (<c>CustomLog ... combined</c> in <c>deploy/config-templates/apache</c>)
    /// and enforces a 30-day retention on them on every server whose Apache it manages (the logrotate
    /// policy of <c>/var/log/apache2</c> installed by <c>install-agent-linux.sh --enable-apache-manage</c>,
    /// <c>APACHE_LOG_RETENTION_DAYS</c>). Its generic production deployments read that enforced value back
    /// from the host and hand it to the site as <see cref="ServerLogRetentionDaysVariable"/> (30, or 0 on a
    /// host that enforces none), so a Compose file that maps the variable states the real number. Outside
    /// Aetheus the owner states it; 0 means "not provided" and keeps the privacy notice unserved.</summary>
    public const int ServerLogRetentionDays = 0;

    /// <summary>Default "last updated" date of the privacy notice page: the date of the package
    /// version that last changed its text.</summary>
    public const string PrivacyNoticeLastUpdated = "2026-11-29";

    /// <summary>How long Aetheus keeps the longest-lived technical telemetry it ingests: the hourly
    /// performance aggregates of the Standard retention profile, 13 months
    /// (<c>DataRetentionProfiles.Standard</c>, purged by <c>AppDataRetentionSweep</c>). Detailed
    /// metrics, logs and errors are kept for a shorter time, so the page states "up to".</summary>
    public const int TelemetryRetentionMonths = 13;

    /// <summary>Lifetime of the essential <c>aetheus_analytics_optout</c> refusal cookie, in days.</summary>
    public const int OptOutCookieLifetimeDays = 365;
}
