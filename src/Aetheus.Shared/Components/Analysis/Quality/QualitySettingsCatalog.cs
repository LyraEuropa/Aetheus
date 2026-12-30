// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;

namespace Aetheus.Shared.Components.Analysis.Quality;

/// <summary>Every quality setting, in the order of the screen and of the file, with Aetheus's own value (PLAN-004). The
/// thresholds come from <see cref="AnalysisQualityThresholds"/>, their only source.</summary>
public static class QualitySettingsCatalog
{
    private const int MaximumLines = 100_000;
    private const int MaximumCount = 100_000;

    public static IReadOnlyList<QualitySettingDefinition> Definitions { get; } =
    [
        Percentage(QualitySettingKeys.LineCoverageMinimum, AnalysisQualityThresholds.MinimumLineCoverage),
        Percentage(QualitySettingKeys.LineCoverageB, 65),
        Percentage(QualitySettingKeys.LineCoverageC, 55),
        Percentage(QualitySettingKeys.LineCoverageD, 40),
        Switch(QualitySettingKeys.LineCoverageBlocking),
        // 0 is "no minimum": the measure is shown and changes nothing.
        Percentage(QualitySettingKeys.BranchCoverageMinimum, 0),
        Percentage(QualitySettingKeys.DuplicationMaximum, AnalysisQualityThresholds.MaximumDuplication),
        Percentage(QualitySettingKeys.DuplicationB, 5),
        Percentage(QualitySettingKeys.DuplicationC, 8),
        Percentage(QualitySettingKeys.DuplicationD, 12),
        Percentage(QualitySettingKeys.DuplicationE, 20),
        Count(QualitySettingKeys.DuplicationBlockIgnoredBelow, 15, 0, MaximumLines),
        Count(QualitySettingKeys.DuplicationBlockCostsAFrom, 50, 1, MaximumLines),
        new(QualitySettingKeys.DuplicationExclude, QualitySettingKind.PatternList,
            JsonSerializer.SerializeToElement<string[]>(["**/GlobalUsings.cs", "**/*.g.cs", "**/*.Designer.cs"])),
        Switch(QualitySettingKeys.DuplicationBlocking),
        Count(QualitySettingKeys.ComplexityMaximum, AnalysisQualityThresholds.MaximumComplexity, 1, MaximumCount),
        Count(QualitySettingKeys.ComplexityB, 20, 1, MaximumCount),
        Count(QualitySettingKeys.ComplexityC, 25, 1, MaximumCount),
        Count(QualitySettingKeys.ComplexityD, 35, 1, MaximumCount),
        Count(QualitySettingKeys.ComplexityE, 50, 1, MaximumCount),
        Switch(QualitySettingKeys.ComplexityBlocking),
        Count(QualitySettingKeys.CyclesMaximum, 0, 0, MaximumCount),
        Count(QualitySettingKeys.CyclesB, 1, 0, MaximumCount),
        Count(QualitySettingKeys.CyclesC, 2, 0, MaximumCount),
        Count(QualitySettingKeys.CyclesD, 4, 0, MaximumCount),
        Count(QualitySettingKeys.CyclesE, 8, 0, MaximumCount),
        Count(QualitySettingKeys.BuildWarningsMaximum, 0, 0, MaximumCount),
        Count(QualitySettingKeys.BuildWarningsB, 5, 0, MaximumCount),
        Count(QualitySettingKeys.BuildWarningsC, 20, 0, MaximumCount),
        Grade(QualitySettingKeys.CriticalFinding, AnalysisFindingsGrade.Critical),
        Grade(QualitySettingKeys.HighFinding, AnalysisFindingsGrade.High),
        Count(QualitySettingKeys.OtherFindingsUpToB, AnalysisFindingsGrade.MaximumForB, 0, MaximumCount),
        Grade(QualitySettingKeys.MinimumDeliveryGrade, AnalysisGrade.F)
    ];

    public static QualityScaleDefinition LineCoverage { get; } = new(
        [QualitySettingKeys.LineCoverageMinimum, QualitySettingKeys.LineCoverageB, QualitySettingKeys.LineCoverageC,
            QualitySettingKeys.LineCoverageD], HigherIsBetter: true);

    public static QualityScaleDefinition Duplication { get; } = new(
        [QualitySettingKeys.DuplicationMaximum, QualitySettingKeys.DuplicationB, QualitySettingKeys.DuplicationC,
            QualitySettingKeys.DuplicationD, QualitySettingKeys.DuplicationE], HigherIsBetter: false);

    public static QualityScaleDefinition Complexity { get; } = new(
        [QualitySettingKeys.ComplexityMaximum, QualitySettingKeys.ComplexityB, QualitySettingKeys.ComplexityC,
            QualitySettingKeys.ComplexityD, QualitySettingKeys.ComplexityE], HigherIsBetter: false);

    public static QualityScaleDefinition Cycles { get; } = new(
        [QualitySettingKeys.CyclesMaximum, QualitySettingKeys.CyclesB, QualitySettingKeys.CyclesC,
            QualitySettingKeys.CyclesD, QualitySettingKeys.CyclesE], HigherIsBetter: false);

    public static QualityScaleDefinition BuildWarnings { get; } = new(
        [QualitySettingKeys.BuildWarningsMaximum, QualitySettingKeys.BuildWarningsB, QualitySettingKeys.BuildWarningsC],
        HigherIsBetter: false);

    /// <summary>The scales of the measures. The limit of the A brings the limits under it back to it.</summary>
    public static IReadOnlyList<QualityScaleDefinition> Scales { get; } =
        [LineCoverage, Duplication, Complexity, Cycles, BuildWarnings];

    /// <summary>The settings that go by two: a duplicated block cannot cost the A while it is ignored, and a critical finding
    /// is never graded better than a high one.</summary>
    public static IReadOnlyList<QualityScaleDefinition> Pairs { get; } =
    [
        new([QualitySettingKeys.DuplicationBlockIgnoredBelow, QualitySettingKeys.DuplicationBlockCostsAFrom], HigherIsBetter: false),
        new([QualitySettingKeys.HighFinding, QualitySettingKeys.CriticalFinding], HigherIsBetter: false)
    ];

    private static readonly Dictionary<string, QualitySettingDefinition> ByKey =
        Definitions.ToDictionary(definition => definition.Key, StringComparer.Ordinal);

    public static QualitySettingDefinition? Find(string key) => ByKey.GetValueOrDefault(key);

    /// <summary>The number that places a value in its order: the number itself, or the rank of a grade.</summary>
    internal static double Rank(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number ? value.GetDouble() : (double)Enum.Parse<AnalysisGrade>(value.GetString()!);

    private static QualitySettingDefinition Percentage(string key, double value) =>
        new(key, QualitySettingKind.Percentage, JsonSerializer.SerializeToElement(value), 0, 100);

    private static QualitySettingDefinition Count(string key, int value, int minimum, int maximum) =>
        new(key, QualitySettingKind.Count, JsonSerializer.SerializeToElement(value), minimum, maximum);

    private static QualitySettingDefinition Grade(string key, AnalysisGrade value) =>
        new(key, QualitySettingKind.Grade, JsonSerializer.SerializeToElement(value.ToString()));

    private static QualitySettingDefinition Switch(string key) =>
        new(key, QualitySettingKind.Switch, JsonSerializer.SerializeToElement(false));
}
