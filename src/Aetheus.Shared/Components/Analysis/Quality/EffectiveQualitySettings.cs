// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;

namespace Aetheus.Shared.Components.Analysis.Quality;

/// <summary>Every setting with its value in force and its origin (<see cref="QualitySettingsMerge"/>), and the same values
/// typed for the code that grades.</summary>
public sealed class EffectiveQualitySettings
{
    private readonly Dictionary<string, EffectiveQualitySetting> _byKey;

    internal EffectiveQualitySettings(IReadOnlyList<EffectiveQualitySetting> settings)
    {
        Settings = settings;
        _byKey = settings.ToDictionary(setting => setting.Key, StringComparer.Ordinal);
    }

    /// <summary>One line per setting of the catalog, in its order.</summary>
    public IReadOnlyList<EffectiveQualitySetting> Settings { get; }

    public EffectiveQualitySetting this[string key] => _byKey[key];

    /// <summary>True when a level changed at least one of <paramref name="keys"/>, or brought it back.</summary>
    public bool IsChanged(IEnumerable<string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return keys.Any(key => this[key].Scope != AnalysisPolicyScope.System);
    }

    public QualityGradeScale LineCoverage => Scale(QualitySettingsCatalog.LineCoverage);
    public QualityGradeScale Duplication => Scale(QualitySettingsCatalog.Duplication);
    public QualityGradeScale Complexity => Scale(QualitySettingsCatalog.Complexity);
    public QualityGradeScale Cycles => Scale(QualitySettingsCatalog.Cycles);
    public QualityGradeScale BuildWarnings => Scale(QualitySettingsCatalog.BuildWarnings);

    /// <summary>Null when no minimum is set: the branch coverage is then shown and changes nothing.</summary>
    public double? BranchCoverageMinimum =>
        Number(QualitySettingKeys.BranchCoverageMinimum) is > 0 and var minimum ? minimum : null;

    public bool LineCoverageBlocks => Switch(QualitySettingKeys.LineCoverageBlocking);
    public bool DuplicationBlocks => Switch(QualitySettingKeys.DuplicationBlocking);
    public bool ComplexityBlocks => Switch(QualitySettingKeys.ComplexityBlocking);

    /// <summary>A duplicated block of fewer lines is ignored.</summary>
    public int DuplicationBlockIgnoredBelow => (int)Number(QualitySettingKeys.DuplicationBlockIgnoredBelow);

    /// <summary>A duplicated block of at least that many lines costs the A; a smaller one is shown without effect.</summary>
    public int DuplicationBlockCostsAFrom => (int)Number(QualitySettingKeys.DuplicationBlockCostsAFrom);

    public IReadOnlyList<string> DuplicationExclude =>
        [.. this[QualitySettingKeys.DuplicationExclude].Value.EnumerateArray().Select(item => item.GetString()!)];

    /// <summary>The best grade left with one open critical finding.</summary>
    public AnalysisGrade CriticalFindingGrade => Grade(QualitySettingKeys.CriticalFinding);

    /// <summary>The best grade left with one open high finding.</summary>
    public AnalysisGrade HighFindingGrade => Grade(QualitySettingKeys.HighFinding);

    /// <summary>The most other findings that still give a B; more give a C.</summary>
    public int OtherFindingsUpToB => (int)Number(QualitySettingKeys.OtherFindingsUpToB);

    /// <summary>The three settings above, for the findings line of a project.</summary>
    public AnalysisFindingsScale Findings => new(CriticalFindingGrade, HighFindingGrade, OtherFindingsUpToB);

    /// <summary>A grade under this one stops the delivery; F lets everything through.</summary>
    public AnalysisGrade MinimumDeliveryGrade => Grade(QualitySettingKeys.MinimumDeliveryGrade);

    private QualityGradeScale Scale(QualityScaleDefinition scale)
    {
        double? Limit(int index) => index < scale.Keys.Count ? Number(scale.Keys[index]) : null;
        return new(Number(scale.Keys[0]), Limit(1), Limit(2), Limit(3), Limit(4), scale.HigherIsBetter);
    }

    private double Number(string key) => this[key].Value.GetDouble();
    private bool Switch(string key) => this[key].Value.GetBoolean();
    private AnalysisGrade Grade(string key) => Enum.Parse<AnalysisGrade>(this[key].Value.GetString()!);
}
