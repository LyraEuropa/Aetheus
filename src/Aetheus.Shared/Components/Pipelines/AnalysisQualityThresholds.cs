// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Shared.Components.Pipelines;

/// <summary>
/// Aetheus's own thresholds of the quality measures, the only place that states them (user decisions 2026-12-27, REG-27b and
/// REG-27c). They are the default of the quality settings (QualitySettingsCatalog, PLAN-004), which the
/// platform, an organization, a project or a pipeline changes. A value in force is read twice: the finding opens past it,
/// and the A of the measure ends at it.
/// </summary>
public static class AnalysisQualityThresholds
{
    /// <summary>Minimum line coverage, in percent.</summary>
    public const double MinimumLineCoverage = 85;

    /// <summary>Maximum duplication, in percent of the lines.</summary>
    public const double MaximumDuplication = 3;

    /// <summary>Maximum cyclomatic complexity of a method. Every method over it is a finding of its own.</summary>
    public const int MaximumComplexity = 15;

    /// <summary>True for the line coverage, whose lowest grade is E (user decision 2026-12-27): alone, it never makes a
    /// project an F.</summary>
    public static bool IsLineCoverage(string? metric) =>
        string.Equals(metric?.Trim(), "coverage.line.percent", StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads the field of a gate step: the default when it is empty or still holds an unresolved
    /// <c>${{ parameters.X }}</c> (a template read before a run gives its values), false when it is no percentage.</summary>
    public static bool TryReadMinimumCoverage(string? value, out double minimum)
    {
        minimum = MinimumLineCoverage;
        if (string.IsNullOrWhiteSpace(value) || value.Contains("${{", StringComparison.Ordinal)) return true;
        return double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out minimum)
            && minimum is > 0 and <= 100;
    }
}
