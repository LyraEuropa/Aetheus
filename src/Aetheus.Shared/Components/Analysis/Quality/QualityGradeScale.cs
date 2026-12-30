// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Analysis.Quality;

/// <summary>The limits in force of a measure, always in order. A null limit is a grade the scale does not reach: everything
/// past the last limit is the next grade, so the line coverage, without a limit of the E, is an E at worst.</summary>
public sealed record QualityGradeScale(double A, double? B, double? C, double? D, double? E, bool HigherIsBetter)
{
    public AnalysisGrade GradeOf(double value)
    {
        double[] limits = [.. new[] { A, B, C, D, E }.OfType<double>()];
        var reached = Array.FindIndex(limits, limit => HigherIsBetter ? value >= limit : value <= limit);
        return (AnalysisGrade)(reached >= 0 ? reached : limits.Length);
    }
}
