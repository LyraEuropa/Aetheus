// SPDX-License-Identifier: EUPL-1.2
using System.IO.Enumeration;
using Aetheus.Back.Components.Analysis.Quality;

namespace Aetheus.Back.Components.Analysis;

/// <summary>What the settings a grading rule reads are, and the five limits they give it.</summary>
internal sealed record QualityGradedMeasure(IReadOnlyList<string> Keys, Func<EffectiveQualitySettings, double?[]> Limits);

/// <summary>The rules that grade a gate, from its <c>analysis_grading</c> block and the settings in force (PLAN-004).
/// <list type="bullet">
/// <item>Without a block, every rule comes from the settings, for the scope of the gate.</item>
/// <item>A rule equal to one a template shipped is a copy of the default: as soon as a level changes a setting it reads, the
/// settings take its place. While none does it keeps its limits, so that no grade moves by itself.</item>
/// <item>Any other rule is a choice of the pipeline and stays, only its missing <c>a</c> being filled in.</item>
/// </list></summary>
internal static class QualityGradingRules
{
    /// <summary>The limit no count reaches: the ladder stops at the grade before it, as the templates write it.</summary>
    private const double Never = 1_000_000;

    public static PipelineAnalysisGradingDefinition Of(PipelineStepDefinition gate, EffectiveQualitySettings settings)
    {
        if (gate.AnalysisGrading is not { } grading) return Default(AnalysisGateScopes.Normalize(gate.AnalysisScope), settings);
        // An invalid minimum of coverage fills nothing: the rule is refused for its missing threshold.
        if (!AnalysisQualityThresholds.TryReadMinimumCoverage(gate.AnalysisMinimumCoverage, out _)) return grading;
        return QualityGradingScales.WithMissingA(grading with
        {
            MinimumGrade = IsAetheusMinimum(grading) ? settings.MinimumDeliveryGrade.ToString() : grading.MinimumGrade,
            Rules = [.. grading.Rules.Select(rule => FollowsTheSettings(rule, settings) ? WithLimits(rule, settings) : rule)]
        }, settings);
    }

    /// <summary>The settings a grading rule of the pipeline decides instead of: those whose limit it does not use, and for a
    /// score of findings or a family of measures those of everything it counts.</summary>
    public static IEnumerable<(string SettingKey, string RuleKey)> Deciding(PipelineStepDefinition gate, EffectiveQualitySettings settings)
    {
        if (gate.AnalysisGrading is null) return [];
        var applied = Of(gate, settings);
        var decided = applied.Rules.SelectMany(rule => DecidedKeys(rule, settings).Select(key => (key, rule.Key)));
        return PipelineAnalysisGradingValidator.TryParseGrade(applied.MinimumGrade, out var minimum) && minimum != settings.MinimumDeliveryGrade
            ? decided.Append((QualitySettingKeys.MinimumDeliveryGrade, $"{AnalysisGradeRejections.GradingKey}.minimum_grade"))
            : decided;
    }

    private static bool IsAetheusMinimum(PipelineAnalysisGradingDefinition grading) =>
        PipelineAnalysisGradingValidator.TryParseGrade(grading.MinimumGrade, out var minimum) && minimum == AnalysisGrade.F;

    private static bool FollowsTheSettings(PipelineAnalysisGradeRuleDefinition rule, EffectiveQualitySettings settings) =>
        MeasureOf(rule) is { } measure && settings.IsChanged(measure.Keys) && ShippedGradingRules.Contains(rule);

    private static PipelineAnalysisGradeRuleDefinition WithLimits(PipelineAnalysisGradeRuleDefinition rule, EffectiveQualitySettings settings)
    {
        var limits = MeasureOf(rule)!.Limits(settings);
        return rule with { A = limits[0], B = limits[1], C = limits[2], D = limits[3], E = limits[4] };
    }

    private static IEnumerable<string> DecidedKeys(PipelineAnalysisGradeRuleDefinition rule, EffectiveQualitySettings settings)
    {
        if (MeasureOf(rule) is not { } measure) return FamilyKeys(rule);
        // The settings count every open finding: a rule on the new ones alone is another grade, whatever its limits.
        if (rule.NewFindingsOnly) return measure.Keys;
        var expected = measure.Limits(settings);
        double?[] written = [rule.A, rule.B, rule.C, rule.D, rule.E];
        // One key gives the whole ladder of a severity; a scale has one key per limit.
        return measure.Keys.Count == 1
            ? written.Select(limit => limit ?? Never).SequenceEqual(expected.Select(limit => limit ?? Never)) ? [] : measure.Keys
            : measure.Keys.Where((_, index) => (written[index] ?? Never) != (expected[index] ?? Never));
    }

    /// <summary>What a rule grades that no single setting gives the limits of.</summary>
    private static IEnumerable<string> FamilyKeys(PipelineAnalysisGradeRuleDefinition rule)
    {
        if (!string.IsNullOrWhiteSpace(rule.Metric))
            return Metrics.Where(metric => FileSystemName.MatchesSimpleExpression(rule.Metric, metric.Key, true))
                .SelectMany(metric => metric.Value.Keys);
        if (!PipelineAnalysisGradingValidator.IsFindingScore(rule)) return [];
        PipelineAnalysisGateRuleValidator.TryParseEnum<AnalysisCategory>(rule.Category, out var category);
        return category == AnalysisCategory.BuildWarnings
            ? QualitySettingsCatalog.BuildWarnings.Keys
            : [QualitySettingKeys.CriticalFinding, QualitySettingKeys.HighFinding, QualitySettingKeys.OtherFindingsUpToB];
    }

    private static QualityGradedMeasure? MeasureOf(PipelineAnalysisGradeRuleDefinition rule)
    {
        if (!string.IsNullOrWhiteSpace(rule.FindingScore)) return null;
        if (!string.IsNullOrWhiteSpace(rule.Metric)) return Metrics.GetValueOrDefault(rule.Metric.Trim());
        PipelineAnalysisGateRuleValidator.TryParseEnum<AnalysisCategory>(rule.Category, out var category);
        PipelineAnalysisGateRuleValidator.TryParseEnum<AnalysisSeverity>(rule.Severity, out var severity);
        return severity switch
        {
            AnalysisSeverity.Critical => new([QualitySettingKeys.CriticalFinding], settings => UpTo(settings.CriticalFindingGrade)),
            AnalysisSeverity.High => new([QualitySettingKeys.HighFinding], settings => UpTo(settings.HighFindingGrade)),
            AnalysisSeverity.Medium when category == AnalysisCategory.BuildWarnings =>
                Scale(QualitySettingsCatalog.BuildWarnings, settings => settings.BuildWarnings),
            AnalysisSeverity.Medium or AnalysisSeverity.Low or AnalysisSeverity.Info =>
                new([QualitySettingKeys.OtherFindingsUpToB], settings => [0, settings.OtherFindingsUpToB, Never, Never, Never]),
            _ => null
        };
    }

    private static readonly Dictionary<string, QualityGradedMeasure> Metrics = new(StringComparer.OrdinalIgnoreCase)
    {
        ["coverage.line.percent"] = Scale(QualitySettingsCatalog.LineCoverage, settings => settings.LineCoverage),
        ["duplication.percentage"] = Scale(QualitySettingsCatalog.Duplication, settings => settings.Duplication),
        ["complexity.cyclomatic.maximum"] = Scale(QualitySettingsCatalog.Complexity, settings => settings.Complexity),
        ["architecture.cycles"] = Scale(QualitySettingsCatalog.Cycles, settings => settings.Cycles)
    };

    // A rule on a metric states its five limits. The coverage has no limit of the E (never an F): the engine drops this one.
    private static QualityGradedMeasure Scale(QualityScaleDefinition definition, Func<EffectiveQualitySettings, QualityGradeScale> read) =>
        new(definition.Keys, settings =>
        {
            var scale = read(settings);
            return [scale.A, scale.B, scale.C, scale.D, scale.E ?? (scale.HigherIsBetter ? 0 : null)];
        });

    /// <summary>One open finding gives <paramref name="grade"/>, and more give no worse.</summary>
    private static double?[] UpTo(AnalysisGrade grade) =>
        [.. Enumerable.Range(0, 5).Select(index => (double?)(index < (int)grade ? 0 : Never))];

    /// <summary>The rules of a gate that writes none: those of the current templates, on the settings.</summary>
    private static PipelineAnalysisGradingDefinition Default(string scope, EffectiveQualitySettings settings)
    {
        var quality = scope == AnalysisGateScopes.Quality;
        return new()
        {
            MinimumGrade = settings.MinimumDeliveryGrade.ToString(),
            RequiredDomains = quality ? ["reliability", "code-quality", "architecture"] : ["security"],
            Rules = [.. (quality ? QualityRules : SecurityRules).Select(rule => WithLimits(rule, settings))]
        };
    }

    private static readonly PipelineAnalysisGradeRuleDefinition[] SecurityRules = BySeverity("security", null);

    private static readonly PipelineAnalysisGradeRuleDefinition[] QualityRules =
    [
        Rule("grade.quality.high", "code-quality", null) with { Severity = "high" },
        Rule("grade.build.warnings", "code-quality", "build-warnings") with { Severity = "medium" },
        Rule("grade.coverage.line", "reliability", "coverage") with { Metric = "coverage.line.percent", Direction = "higher-is-better" },
        Rule("grade.duplication", "code-quality", "duplication") with { Metric = "duplication.percentage" },
        Rule("grade.complexity.maximum", "code-quality", "code-quality") with { Metric = "complexity.cyclomatic.maximum" },
        Rule("grade.architecture.cycles", "architecture", "architecture") with { Metric = "architecture.cycles" },
        .. BySeverity("architecture", "architecture")
    ];

    private static PipelineAnalysisGradeRuleDefinition[] BySeverity(string domain, string? category) =>
        [.. new[] { "critical", "high", "medium", "low", "info" }.Select(severity =>
            Rule($"grade.{domain}.{severity}", domain, category) with { Severity = severity })];

    private static PipelineAnalysisGradeRuleDefinition Rule(string key, string domain, string? category) =>
        new() { Key = key, Domain = domain, Category = category, Direction = "lower-is-better" };
}
