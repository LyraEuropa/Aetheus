// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Back.Components.Analysis;

/// <summary>
/// The precision an analysis metric is shown and compared at (O-35). Every analysis metric (coverage and
/// duplication percentages, average and maximum cyclomatic complexity, counts) is shown with at most two
/// decimals, in the finding message ("0.##") as on the analysis pages. A degradation is judged on those shown
/// values: a move below the last shown decimal (92.2749 then 92.2731, both shown 92.27) is measurement noise
/// and is not a degradation, while one shown step worse (0.01 point of coverage, 0.01 of average complexity,
/// one more method for a count) is one. Display and comparison use the same rounding, so a degradation finding
/// never says "92.27, it was 92.27".
/// </summary>
internal static class AnalysisMetricPrecision
{
    /// <summary>Decimals a metric value is shown and compared with.</summary>
    public const int Decimals = 2;

    /// <summary>The value as it is shown: rounded half away from zero to <see cref="Decimals"/> decimals,
    /// the rounding of the "0.##" format.</summary>
    public static double Shown(double value) => Math.Round(value, Decimals, MidpointRounding.AwayFromZero);

    /// <summary>The shown value as text, invariant culture.</summary>
    public static string Format(double value) => Shown(value).ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>True when <paramref name="value"/> is worse than <paramref name="baseline"/> once both are
    /// rounded to the shown precision; equal shown values are never a degradation.</summary>
    public static bool IsWorse(double value, double baseline, bool higherIsBetter)
    {
        var shown = Shown(value);
        var shownBaseline = Shown(baseline);
        return higherIsBetter ? shown < shownBaseline : shown > shownBaseline;
    }
}
