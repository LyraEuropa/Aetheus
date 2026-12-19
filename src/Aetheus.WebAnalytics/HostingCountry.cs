// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.WebAnalytics;

/// <summary>Reads the ISO 3166-1 alpha-2 country of the hosting provider: whether it is valid, whether
/// it lies in the European Economic Area (the 27 Member States, Iceland, Liechtenstein, Norway), and
/// its name for the page.</summary>
internal static class HostingCountry
{
    // EU-27 + EEA (IS, LI, NO). Greece is GR in ISO 3166-1; the EU's own code EL is accepted too.
    private static readonly HashSet<string> EuropeanEconomicArea = new(StringComparer.Ordinal)
    {
        "AT", "BE", "BG", "HR", "CY", "CZ", "DK", "EE", "FI", "FR", "DE", "GR", "EL", "HU", "IE",
        "IT", "LV", "LT", "LU", "MT", "NL", "PL", "PT", "RO", "SK", "SI", "ES", "SE",
        "IS", "LI", "NO"
    };

    // The two-letter regions of the cultures the runtime knows (empty when globalization is invariant):
    // only those get a name, so RegionInfo is never built for a code the runtime would refuse.
    private static readonly Lazy<HashSet<string>> KnownRegions = new(() =>
        CultureInfo.GetCultures(CultureTypes.SpecificCultures)
            .Select(culture => culture.Name[(culture.Name.LastIndexOf('-') + 1)..])
            .Where(IsValid)
            .ToHashSet(StringComparer.Ordinal));

    public static string Normalize(string value) => value.Trim().ToUpperInvariant();

    public static bool IsValid(string code) =>
        code.Length == 2 && code.All(character => character is >= 'A' and <= 'Z');

    public static bool IsInEuropeanEconomicArea(string code) => EuropeanEconomicArea.Contains(code);

    /// <summary>The country name in the current UI culture followed by its code ("France (FR)"), or the
    /// code alone when the runtime does not know the region.</summary>
    public static string DisplayName(string code) =>
        KnownRegions.Value.Contains(code)
            ? $"{new RegionInfo(code).DisplayName} ({code})"
            : code;
}
