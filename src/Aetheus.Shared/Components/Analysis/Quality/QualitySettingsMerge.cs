// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;

namespace Aetheus.Shared.Components.Analysis.Quality;

/// <summary>The settings in force from the documents of the levels: Aetheus, then platform, organization, project,
/// pipeline, setting by setting, the most precise level winning (PLAN-004). A list is one value: it replaces the one
/// above.</summary>
public static class QualitySettingsMerge
{
    /// <param name="levels">The levels that apply, in any order, each scope at most once.</param>
    public static EffectiveQualitySettings Merge(IEnumerable<QualitySettingsLevel> levels)
    {
        ArgumentNullException.ThrowIfNull(levels);
        var ordered = levels.OrderByDescending(level => level.Scope).ToList();
        if (ordered.Any(level => level.Scope == AnalysisPolicyScope.System)
            || ordered.DistinctBy(level => level.Scope).Count() != ordered.Count)
            throw new ArgumentException("Each level applies once, and Aetheus's own values are not a level.", nameof(levels));

        var effective = QualitySettingsCatalog.Definitions.ToDictionary(
            definition => definition.Key,
            definition => Pick(definition, ordered),
            StringComparer.Ordinal);
        foreach (var scale in QualitySettingsCatalog.Scales.Concat(QualitySettingsCatalog.Pairs))
            BringBack(scale, effective);
        return new([.. QualitySettingsCatalog.Definitions.Select(definition => effective[definition.Key])]);
    }

    /// <summary>Reads back the settings a run kept: the values frozen at its first evaluation, a setting they do not hold
    /// being Aetheus's. The rules that decided are left out, each evaluation finds its own.</summary>
    public static EffectiveQualitySettings FromSnapshot(IEnumerable<EffectiveQualitySetting> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var kept = settings.ToDictionary(setting => setting.Key, StringComparer.Ordinal);
        return new([.. Merge([]).Settings.Select(
            own => kept.TryGetValue(own.Key, out var setting) ? setting with { DecidedBy = null } : own)]);
    }

    private static EffectiveQualitySetting Pick(QualitySettingDefinition definition, List<QualitySettingsLevel> ordered)
    {
        foreach (var level in ordered)
        {
            if (level.Document.Values.TryGetValue(definition.Key, out var value))
                return new() { Key = definition.Key, Value = value, Scope = level.Scope, Name = level.Name, Version = level.Version };
        }
        return new() { Key = definition.Key, Value = definition.AetheusValue, Scope = AnalysisPolicyScope.System };
    }

    /// <summary>A limit stricter than the one of the grade above it takes that one, with its origin: a minimum set to 60
    /// brings the B at 65 back to 60. The limits in force are therefore always in order, whatever each level wrote.</summary>
    private static void BringBack(QualityScaleDefinition scale, Dictionary<string, EffectiveQualitySetting> effective)
    {
        foreach (var (betterKey, key) in scale.Keys.Zip(scale.Keys.Skip(1)))
        {
            var better = effective[betterKey];
            var current = effective[key];
            if (scale.IsStricter(QualitySettingsCatalog.Rank(current.Value), QualitySettingsCatalog.Rank(better.Value)))
                effective[key] = better with { Key = key, BroughtBackFrom = current.Value };
        }
    }
}
