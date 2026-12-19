// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;

namespace Aetheus.Back.Components.Analysis.DependencyUpdates;

/// <summary>One package NuGet audit flagged in a run log: its id as written, its version, the advisory when the line names one, and the code
/// (<c>NU1901</c> low to <c>NU1904</c> critical).</summary>
internal sealed record NuGetAuditFinding(string PackageName, string Version, string? Advisory, string Code);

/// <summary>
/// O-23: reads the NuGet audit warnings (or errors, under <c>TreatWarningsAsErrors</c>) of a restore or build in a run log, such as
/// <c>warning NU1903: Package 'System.Text.Json' 8.0.4 has a known high severity vulnerability, https://github.com/advisories/GHSA-8g4q-xg66-9fp4</c>.
/// Only the code, the quoted package id and the version after it are relied on, so a localized SDK message still reads; the id and the version
/// must have the shape NuGet allows, so nothing else of a log line is ever taken for a package. A pure function.
/// </summary>
internal static partial class NuGetAuditWarnings
{
    /// <summary>The most findings one run is read for: a log with more is cut there, the rest waits for the next run or the daily pass.</summary>
    public const int MaxFindings = 50;

    /// <summary>The distinct findings of <paramref name="lines"/> (package compared without case, as NuGet does), in the order first seen.</summary>
    public static IReadOnlyList<NuGetAuditFinding> Parse(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var found = new List<NuGetAuditFinding>();
        var seen = new HashSet<(string, string)>();
        foreach (var line in lines)
        {
            foreach (Match match in Warning().Matches(line))
            {
                var finding = new NuGetAuditFinding(
                    match.Groups["id"].Value, match.Groups["version"].Value,
                    match.Groups["advisory"].Success ? match.Groups["advisory"].Value.ToUpperInvariant()[..4] + match.Groups["advisory"].Value[4..].ToLowerInvariant() : null,
                    match.Groups["code"].Value.ToUpperInvariant());
                if (!seen.Add((finding.PackageName.ToLowerInvariant(), finding.Version.ToLowerInvariant()))) continue;
                found.Add(finding);
                if (found.Count == MaxFindings) return found;
            }
        }

        return found;
    }

    // The code, then the first quoted NuGet id followed by a whole version (atomic: never a shorter prefix of it), then (on the same line) a GitHub advisory id if there is one.
    [GeneratedRegex(
        @"\b(?<code>NU190[1-4])\s*:[^'\r\n]*'(?<id>[A-Za-z0-9][A-Za-z0-9._\-]{0,127})'\s+(?<version>(?>\d+(?:\.\d+){1,3}(?:-[0-9A-Za-z.\-]+)?(?:\+[0-9A-Za-z.\-]+)?))(?=[\s,]|\z)(?:[^\r\n]*?\b(?<advisory>GHSA-[0-9a-z]{4}-[0-9a-z]{4}-[0-9a-z]{4})\b)?",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Warning();
}
