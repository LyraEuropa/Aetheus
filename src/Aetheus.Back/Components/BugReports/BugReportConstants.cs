// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.BugReports;

/// <summary>Names of the bug report ingestion path (docs/contracts/bug-report-api.md).</summary>
internal static class BugReportConstants
{
    /// <summary>Authentication scheme registered in <c>Program.cs</c>.</summary>
    public const string SchemeName = "BugReportKey";

    /// <summary>The header that carries the ingestion key.</summary>
    public const string KeyHeader = "X-Bug-Report-Key";

    /// <summary>Recognizable non-secret prefix of every ingestion key.</summary>
    public const string KeyPrefix = "aeth_bug_";

    /// <summary>Stored display prefix: the recognizable part plus four random characters.</summary>
    public const int PrefixDisplayLength = 13;

    /// <summary>Claim carrying the project the key belongs to.</summary>
    public const string ProjectIdClaimType = "aetheus:bug_report_project";

    /// <summary>Claim carrying the key id.</summary>
    public const string KeyIdClaimType = "aetheus:bug_report_key";

    /// <summary>The rate limiter policy applied before the key is known (per address).</summary>
    public const string RateLimitPolicy = "bug-report-ingest";

    /// <summary>Reports accepted per key and minute.</summary>
    public const int PermitsPerKeyPerMinute = 30;

    /// <summary>A key's last-use stamp is rewritten at most this often.</summary>
    public static readonly TimeSpan LastUsedThrottle = TimeSpan.FromMinutes(1);
}
