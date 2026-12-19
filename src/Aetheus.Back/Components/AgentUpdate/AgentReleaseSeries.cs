// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using NuGet.Versioning;

namespace Aetheus.Back.Components.AgentUpdate;

/// <summary>The <c>major.minor</c> agent series a backend adopts (ADR-062): the series of its
/// <c>AetheusAgentVersionPrefix</c>. A backend only ever offers an agent release of its own series.</summary>
public readonly record struct AgentReleaseSeries(int Major, int Minor)
{
    /// <summary>Reads <c>major.minor</c> or <c>major.minor.patch</c> (the patch is ignored): plain
    /// non-negative decimal numbers, nothing else.</summary>
    public static bool TryParse(string? text, out AgentReleaseSeries series)
    {
        series = default;
        var parts = (text ?? string.Empty).Trim().Split('.');
        if (parts.Length is not (2 or 3)
            || !parts.All(part => int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
        {
            return false;
        }

        series = new AgentReleaseSeries(
            int.Parse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture),
            int.Parse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture));
        return true;
    }

    internal static AgentReleaseSeries Of(NuGetVersion version) => new(version.Major, version.Minor);

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}");
}
