// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Analysis;

/// <summary>
/// Recette R-7: the grade of the project's general "Findings" line, computed from its open findings by severity. Without
/// settings it is Aetheus's own scale (owner decision of 2026-10-25, ADR-030): no open finding is an A; only medium, low or
/// info findings are a B up to 5 findings and a C from 6; at least one high finding is a D whatever the count; at least one
/// critical finding is an F. The settings of the project (<c>findings.*</c>, PLAN-004) move the three limits. The findings
/// that are not high or critical never go below C.
/// </summary>
public static class AnalysisFindingsGrade
{
    /// <summary>The most medium, low and info findings that still grade B, by default.</summary>
    public const int MaximumForB = 5;

    /// <summary>The best grade left with one open critical finding, by default.</summary>
    public const AnalysisGrade Critical = AnalysisGrade.F;

    /// <summary>The best grade left with one open high finding, by default.</summary>
    public const AnalysisGrade High = AnalysisGrade.D;

    /// <summary>The scale of a project whose levels change none of it.</summary>
    public static AnalysisFindingsScale AetheusScale { get; } = new(Critical, High, MaximumForB);

    /// <param name="scale">The scale in force for the project; null for what has no settings (the host of a server).</param>
    public static AnalysisGrade Of(AnalysisGradeFindingCountsDto counts, AnalysisFindingsScale? scale = null)
    {
        ArgumentNullException.ThrowIfNull(counts);
        scale ??= AetheusScale;
        var others = counts.Medium + counts.Low + counts.Info;
        // The worst of the three, as a setting may grade a high finding better than many others.
        return new[]
        {
            counts.Critical > 0 ? scale.Critical : AnalysisGrade.A,
            counts.High > 0 ? scale.High : AnalysisGrade.A,
            others == 0 ? AnalysisGrade.A
                : others <= scale.MaximumForB ? AnalysisGrade.B
                : AnalysisGrade.C
        }.Max();
    }

    /// <summary>The line of a project: the counts and the grade they give.</summary>
    public static AnalysisGradeFindingsDto For(AnalysisGradeFindingCountsDto counts, AnalysisFindingsScale? scale = null) =>
        new() { Counts = counts, Grade = Of(counts, scale) };
}
