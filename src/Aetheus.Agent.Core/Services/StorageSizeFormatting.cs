// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text.RegularExpressions;

namespace Aetheus.Agent.Core.Services;

internal static class StorageSizeFormatting
{
    public static long GiB(int value) => checked((long)value * 1024 * 1024 * 1024);

    public static string FormatBytes(long bytes) =>
        bytes >= GiB(1)
            ? $"{bytes / (double)GiB(1):0.##} Go"
            : $"{bytes / (1024d * 1024d):0.##} Mo";

    internal static long ParseSizeBytes(string value)
    {
        var match = Regex.Match(value.Trim(), @"^(?<n>[0-9]+(?:[.,][0-9]+)?)\s*(?<u>[kmgtp](?:i?b)?|bytes?)?\*?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (!match.Success) return 0;
        var number = double.Parse(match.Groups["n"].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
        var multiplier = SizeUnitMultipliers.TryGetValue(match.Groups["u"].Value.ToUpperInvariant(), out var unit) ? unit : 1d;
        return checked((long)(number * multiplier));
    }

    /// <summary>Decimal (K, KB...) and binary (KIB...) size units; anything else, bytes included, is 1.</summary>
    private static readonly System.Collections.Frozen.FrozenDictionary<string, double> SizeUnitMultipliers =
        System.Collections.Frozen.FrozenDictionary.ToFrozenDictionary(new Dictionary<string, double>
        {
            ["K"] = 1_000d,
            ["KB"] = 1_000d,
            ["KIB"] = 1_024d,
            ["M"] = 1_000_000d,
            ["MB"] = 1_000_000d,
            ["MIB"] = 1_048_576d,
            ["G"] = 1_000_000_000d,
            ["GB"] = 1_000_000_000d,
            ["GIB"] = 1_073_741_824d,
            ["T"] = 1_000_000_000_000d,
            ["TB"] = 1_000_000_000_000d,
            ["TIB"] = 1_099_511_627_776d,
            ["P"] = 1_000_000_000_000_000d,
            ["PB"] = 1_000_000_000_000_000d,
            ["PIB"] = 1_125_899_906_842_624d
        }, StringComparer.Ordinal);

    /// <summary>The <c>Total:</c> and <c>Reclaimable:</c> summary lines of <c>docker buildx du</c>.</summary>
    internal static (long Total, long Reclaimable) ParseBuildxDu(string stdout)
    {
        long total = 0;
        long reclaimable = 0;
        foreach (var rawLine in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (rawLine.StartsWith("Total:", StringComparison.OrdinalIgnoreCase))
                total = ParseSizeBytes(rawLine["Total:".Length..]);
            else if (rawLine.StartsWith("Reclaimable:", StringComparison.OrdinalIgnoreCase))
                reclaimable = ParseSizeBytes(rawLine["Reclaimable:".Length..]);
        }
        return (total, reclaimable);
    }

    internal static bool IsBuilderNotFound(string? stderr) =>
        stderr is not null
        && stderr.Contains("no builder", StringComparison.OrdinalIgnoreCase)
        && stderr.Contains("found", StringComparison.OrdinalIgnoreCase);
}
