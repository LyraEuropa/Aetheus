// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Aetheus.Back.Components.Analysis;

/// <summary>The settings one analysis is judged with, read once for it: its findings, its gate and its grade use the same
/// values (PLAN-004).</summary>
/// <param name="Errors">What the <c>quality_settings</c> block of the pipeline holds that cannot be used: it applies nothing,
/// and the grade says it with an F.</param>
public sealed record RunQualitySettings(EffectiveQualitySettings Settings, IReadOnlyList<string> Errors)
{
    /// <param name="levels">The stored levels of the project; none gives Aetheus's own values.</param>
    /// <param name="pipelineYaml">The definition the run keeps.</param>
    public static RunQualitySettings Of(IEnumerable<QualitySettingsLevel> levels, string pipelineYaml)
    {
        var pipeline = ReadPipeline(pipelineYaml);
        return new(QualitySettingsMerge.Merge(pipeline.Level is { } level ? levels.Append(level) : levels), pipeline.Errors);
    }

    /// <summary>The values an earlier report of the same run froze.</summary>
    public static RunQualitySettings Frozen(IEnumerable<EffectiveQualitySetting> settings, string pipelineYaml) =>
        new(QualitySettingsMerge.FromSnapshot(settings), ReadPipeline(pipelineYaml).Errors);

    private static PipelineQualityReading ReadPipeline(string yaml)
    {
        if (YamlParsingHelper.ParseAndValidate(yaml) is not { } definition) return new(null, []);
        var qualityGate = AnalysisGates.Find(YamlParsingHelper.FlattenJobs(definition), AnalysisGateScopes.Quality);
        return PipelineQualitySettings.Read(definition.QualitySettings, qualityGate, definition.Name);
    }

    /// <summary>The settings as the run keeps them: each value with the rules that decided instead of it.</summary>
    internal IReadOnlyList<EffectiveQualitySetting> Snapshot(IEnumerable<(string SettingKey, QualityDecidingRule Rule)> deciding)
    {
        var rules = deciding.ToLookup(item => item.SettingKey, item => item.Rule, StringComparer.Ordinal);
        return [.. Settings.Settings.Select(setting => rules.Contains(setting.Key)
            ? setting with { DecidedBy = [.. rules[setting.Key].Distinct()] }
            : setting)];
    }

    internal static string Hash(IEnumerable<EffectiveQualitySetting> snapshot) => Convert.ToHexStringLower(SHA256.HashData(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(snapshot.Select(setting => setting with { DecidedBy = null }), JsonSerializerOptions.Web))));
}
