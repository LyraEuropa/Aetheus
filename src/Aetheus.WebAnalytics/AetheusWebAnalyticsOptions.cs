// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Aetheus.WebAnalytics;

public sealed class AetheusWebAnalyticsOptions
{
    public bool Enabled { get; set; }
    public int ApplicationId { get; set; }
    public string SiteId { get; set; } = string.Empty;
    public Uri? IngestEndpoint { get; set; }
    public string IngestKey { get; set; } = string.Empty;
    public string PseudonymizationKey { get; set; } = string.Empty;
    public int PseudonymizationKeyVersion { get; set; } = 1;
    public bool ProductionOnly { get; set; } = true;
    public bool HonorDoNotTrack { get; set; } = true;
    public bool EnablePrivacyPage { get; set; }
    public int SessionTimeoutMinutes { get; set; } = 30;
    public int DetailedRetentionDays { get; set; } = 30;
    public int SessionRetentionDays { get; set; } = 90;
    public int AggregateRetentionMonths { get; set; } = 25;
    public int ExportIntervalMilliseconds { get; set; } = 3000;
    public string DisplayTimeZone { get; set; } = "UTC";
    /// <summary>Data controller shown on the information page. Starts at
    /// <see cref="AetheusWebAnalyticsDefaults.ControllerName"/>; the variable
    /// <see cref="AetheusWebAnalyticsDefaults.ControllerNameVariable"/> overrides it.</summary>
    public string ControllerName { get; set; } = AetheusWebAnalyticsDefaults.ControllerName;
    /// <summary>Contact address shown on the information page. Starts at
    /// <see cref="AetheusWebAnalyticsDefaults.Contact"/>; the variable
    /// <see cref="AetheusWebAnalyticsDefaults.ContactVariable"/> overrides it.</summary>
    public string Contact { get; set; } = AetheusWebAnalyticsDefaults.Contact;
    /// <summary>Hosting provider shown on the information page and, when declared, for the technical
    /// telemetry. Starts at <see cref="AetheusWebAnalyticsDefaults.HostingDescription"/>; the variable
    /// <see cref="AetheusWebAnalyticsDefaults.HostingDescriptionVariable"/> overrides it.</summary>
    public string HostingDescription { get; set; } = AetheusWebAnalyticsDefaults.HostingDescription;
    public string PrivacyNoticeVersion { get; set; } = "2026-07-23";
    /// <summary>Serves the general privacy notice <c>/privacy</c>. Off unless the application sets it
    /// (code or its own <c>appsettings.json</c>; no environment variable). Unlike the
    /// audience-measurement page it does not need <see cref="Enabled"/>: a site keeps its notice when
    /// the measurement is off, and the notice then leaves the measurement out.</summary>
    public bool EnablePrivacyNoticePage { get; set; }
    /// <summary>Legal name of the hosting provider, the recipient named on the privacy notice. Starts
    /// at <see cref="AetheusWebAnalyticsDefaults.HostingProviderName"/>; the variable
    /// <see cref="AetheusWebAnalyticsDefaults.HostingProviderNameVariable"/> overrides it.</summary>
    public string HostingProviderName { get; set; } = AetheusWebAnalyticsDefaults.HostingProviderName;
    /// <summary>ISO 3166-1 alpha-2 country of the hosting provider. Starts at
    /// <see cref="AetheusWebAnalyticsDefaults.HostingProviderCountry"/>; the variable
    /// <see cref="AetheusWebAnalyticsDefaults.HostingProviderCountryVariable"/> overrides it.</summary>
    public string HostingProviderCountry { get; set; } = AetheusWebAnalyticsDefaults.HostingProviderCountry;
    /// <summary>Retention of the web server access logs in days, stated on the privacy notice. Starts at
    /// <see cref="AetheusWebAnalyticsDefaults.ServerLogRetentionDays"/> (0, not provided); the variable
    /// <see cref="AetheusWebAnalyticsDefaults.ServerLogRetentionDaysVariable"/> overrides it.</summary>
    public int ServerLogRetentionDays { get; set; } = AetheusWebAnalyticsDefaults.ServerLogRetentionDays;
    /// <summary>Cookies the host sets itself, listed on the privacy notice after the package's
    /// own.</summary>
    public IReadOnlyList<PrivacyNoticeCookie> HostCookies { get; set; } = [];
    /// <summary>"Last updated" date shown on the privacy notice.</summary>
    public string PrivacyNoticeLastUpdated { get; set; } = AetheusWebAnalyticsDefaults.PrivacyNoticeLastUpdated;
    /// <summary>Shows the optional "Technical telemetry" section on the information page. Its retention
    /// is fixed by the package and its hosting is <see cref="HostingDescription"/>.</summary>
    public bool DeclareTechnicalTelemetry { get; set; }
    public IReadOnlyList<string> ExcludedIpNetworks { get; set; } = [];
    /// <summary>Allows a browser-supplied opaque visitor identifier when the host cannot
    /// authenticate SPA visitors. Disabled by default; host authentication takes
    /// precedence.</summary>
    public bool AcceptDeclaredUserId { get; set; }

    public Func<HttpContext, string?> AuthenticatedUserIdResolver { get; set; } = context =>
        context.User.FindFirstValue(ClaimTypes.NameIdentifier);
    public Func<HttpContext, ValueTask<bool>>? AuthenticatedOptOutResolver { get; set; }
    public Func<HttpContext, bool, ValueTask>? AuthenticatedOptOutWriter { get; set; }

    /// <summary>Names of the variables whose resolved value (default or override) is empty. The
    /// information page needs all three.</summary>
    public IReadOnlyList<string> MissingPrivacyVariables
    {
        get
        {
            List<string> missing = [];
            if (string.IsNullOrWhiteSpace(ControllerName))
                missing.Add(AetheusWebAnalyticsDefaults.ControllerNameVariable);
            if (string.IsNullOrWhiteSpace(Contact))
                missing.Add(AetheusWebAnalyticsDefaults.ContactVariable);
            if (string.IsNullOrWhiteSpace(EffectiveHostingDescription))
                missing.Add(AetheusWebAnalyticsDefaults.HostingDescriptionVariable);
            return missing;
        }
    }

    /// <summary>The hosting text of the audience-measurement page: <see cref="HostingDescription"/>,
    /// or, when it is empty, <see cref="HostingProviderName"/> followed by its country code. A host on
    /// 1.3.1/1.4.0 that only sets the description sees no change.</summary>
    public string EffectiveHostingDescription
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(HostingDescription))
                return HostingDescription;
            if (string.IsNullOrWhiteSpace(HostingProviderName))
                return string.Empty;
            var country = HostingCountry.Normalize(HostingProviderCountry);
            return HostingCountry.IsValid(country)
                ? $"{HostingProviderName.Trim()} ({country})"
                : HostingProviderName.Trim();
        }
    }

    /// <summary>True when the information page is switched on and complete: only then is it served and
    /// linked. A switched-on page with an empty value is not served (404) instead of publishing an
    /// incomplete notice.</summary>
    public bool IsPrivacyPageServed =>
        Enabled && EnablePrivacyPage && MissingPrivacyVariables.Count == 0;

    /// <summary>What the privacy notice still lacks: the variables whose resolved value is empty (or,
    /// for the country, not an ISO 3166-1 alpha-2 code; for the log retention, not a positive number of
    /// days) and each incomplete <c>HostCookies[i]</c> entry.</summary>
    public IReadOnlyList<string> MissingPrivacyNoticeVariables
    {
        get
        {
            List<string> missing = [];
            if (string.IsNullOrWhiteSpace(ControllerName))
                missing.Add(AetheusWebAnalyticsDefaults.ControllerNameVariable);
            if (string.IsNullOrWhiteSpace(Contact))
                missing.Add(AetheusWebAnalyticsDefaults.ContactVariable);
            if (string.IsNullOrWhiteSpace(HostingProviderName))
                missing.Add(AetheusWebAnalyticsDefaults.HostingProviderNameVariable);
            if (!HostingCountry.IsValid(HostingCountry.Normalize(HostingProviderCountry)))
                missing.Add(AetheusWebAnalyticsDefaults.HostingProviderCountryVariable);
            if (ServerLogRetentionDays <= 0)
                missing.Add(AetheusWebAnalyticsDefaults.ServerLogRetentionDaysVariable);
            for (var index = 0; index < HostCookies.Count; index++)
            {
                if (!HostCookies[index].IsComplete)
                    missing.Add($"HostCookies[{index}]");
            }
            return missing;
        }
    }

    /// <summary>True when the privacy notice is switched on and complete: only then is it served and
    /// linked. A switched-on notice with a missing value answers 404 instead of publishing an
    /// incomplete notice.</summary>
    public bool IsPrivacyNoticeServed =>
        EnablePrivacyNoticePage && MissingPrivacyNoticeVariables.Count == 0;

    internal void Validate()
    {
        if (EnablePrivacyNoticePage && string.IsNullOrWhiteSpace(PrivacyNoticeLastUpdated))
            throw new InvalidOperationException("The privacy notice page requires a last-updated date.");
        if (!Enabled)
            return;
        ValidateIdentityAndIngest();
        ValidateRetention();
        ValidatePrivacyPage();
        if (ExcludedIpNetworks.Any(network => !IpNetworkMatcher.IsValid(network)))
            throw new InvalidOperationException(
                "ExcludedIpNetworks entries must be exact IP addresses or valid IPv4/IPv6 CIDR networks.");
        _ = TimeZoneInfo.FindSystemTimeZoneById(DisplayTimeZone);
    }

    private void ValidateIdentityAndIngest()
    {
        if (ApplicationId <= 0)
            throw new InvalidOperationException("Aetheus Web Analytics requires a positive application id.");
        if (!SiteIdPolicy.IsValid(SiteId))
            throw new InvalidOperationException("SiteId must contain 1 to 64 lowercase letters, digits, dots, or hyphens.");
        if (IngestEndpoint is null || IngestEndpoint.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Aetheus Web Analytics requires an HTTPS ingestion endpoint.");
        if (string.IsNullOrWhiteSpace(IngestKey))
            throw new InvalidOperationException("Aetheus Web Analytics requires an ingestion key.");
        if (PseudonymizationKey.Length < 32)
            throw new InvalidOperationException("PseudonymizationKey must contain at least 32 characters.");
        if (PseudonymizationKeyVersion <= 0)
            throw new InvalidOperationException("PseudonymizationKeyVersion must be positive.");
    }

    private void ValidateRetention()
    {
        if (SessionTimeoutMinutes is < 5 or > 120)
            throw new InvalidOperationException("SessionTimeoutMinutes must be between 5 and 120.");
        if (DetailedRetentionDays is < 7 or > 90)
            throw new InvalidOperationException("DetailedRetentionDays must be between 7 and 90.");
        if (SessionRetentionDays is < 30 or > 180)
            throw new InvalidOperationException("SessionRetentionDays must be between 30 and 180.");
        if (AggregateRetentionMonths is < 13 or > 37)
            throw new InvalidOperationException("AggregateRetentionMonths must be between 13 and 37.");
        if (ExportIntervalMilliseconds is < 100 or > 10_000)
            throw new InvalidOperationException("ExportIntervalMilliseconds must be between 100 and 10000.");
    }

    private void ValidatePrivacyPage()
    {
        if (EnablePrivacyPage && string.IsNullOrWhiteSpace(PrivacyNoticeVersion))
            throw new InvalidOperationException("The privacy page requires a notice version.");
    }
}
