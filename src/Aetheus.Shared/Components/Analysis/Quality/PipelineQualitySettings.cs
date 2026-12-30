// SPDX-License-Identifier: EUPL-1.2
using System.Collections;
using System.Globalization;
using System.Text.Json;

namespace Aetheus.Shared.Components.Analysis.Quality;

/// <summary>The level of the pipeline (PLAN-004): what its YAML writes under <c>quality_settings</c>, with what the two
/// former fields of its quality gate say, <c>analysis_minimum_coverage</c> and the <c>strict</c> preset. Nothing of it is
/// stored: Git versions the file.</summary>
public static class PipelineQualitySettings
{
    /// <summary>The root key of a pipeline.</summary>
    public const string BlockKey = "quality_settings";

    // The deepest key has 4 parts. A YAML alias may point back to its own block, or multiply it: both stop here.
    private const int MaximumDepth = 5;
    private const int MaximumEntries = 200;

    /// <param name="block">The block, as the YAML reader gives it; null when the pipeline has none.</param>
    /// <param name="qualityGate">The <c>analysis-gate</c> step of the quality scope; null when the pipeline has none.</param>
    /// <param name="pipelineName">What names the level in the origin of a value.</param>
    public static PipelineQualityReading Read(
        IReadOnlyDictionary<string, object?>? block, PipelineStepDefinition? qualityGate, string? pipelineName)
    {
        // A value still waiting for a parameter (a template read before a run gives its values) says nothing yet.
        var written = Flatten(block)
            .Where(value => !(value.Value is string text && text.Contains("${{", StringComparison.Ordinal)))
            .Select(value => KeyValuePair.Create(value.Key, ToJson(value.Key, value.Value)));
        var errors = QualitySettingsValidator.TryRead(written, out var document);
        var values = document?.Values.ToDictionary() ?? [];
        // The block wins over both former fields: it names its setting, and a pipeline changes that of its template with it.
        // The template always passes its parameter, so its default is no choice of the pipeline.
        if (AnalysisQualityThresholds.TryReadMinimumCoverage(qualityGate?.AnalysisMinimumCoverage, out var minimum)
            && minimum != AnalysisQualityThresholds.MinimumLineCoverage)
            values.TryAdd(QualitySettingKeys.LineCoverageMinimum, JsonSerializer.SerializeToElement(minimum));
        if (IsStrict(qualityGate))
        {
            values.TryAdd(QualitySettingKeys.DuplicationBlocking, JsonSerializer.SerializeToElement(true));
            values.TryAdd(QualitySettingKeys.ComplexityBlocking, JsonSerializer.SerializeToElement(true));
        }
        return new(
            values.Count == 0 ? null : new(AnalysisPolicyScope.Pipeline, pipelineName, 0, new QualitySettingsDocument(values)),
            [.. errors.Select(error => $"{BlockKey}: {error.Message}")]);
    }

    /// <summary>True when the gate asks that the duplication and the complexity stop the delivery.</summary>
    public static bool IsStrict(PipelineStepDefinition? gate) =>
        string.Equals(gate?.AnalysisPreset?.Trim(), "strict", StringComparison.OrdinalIgnoreCase);

    /// <summary>The block of a pipeline over the one of the template it extends, setting by setting; a list is one value. The
    /// result is written flat, each key being the path of its setting.</summary>
    public static Dictionary<string, object?>? Merge(
        IReadOnlyDictionary<string, object?>? parent, IReadOnlyDictionary<string, object?>? child)
    {
        if (parent is null && child is null) return null;
        var merged = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in Flatten(parent).Concat(Flatten(child))) merged[key] = value;
        return merged;
    }

    private static IEnumerable<KeyValuePair<string, object?>> Flatten(IReadOnlyDictionary<string, object?>? block) =>
        block is null ? [] : block.SelectMany(entry => Flatten(entry.Key, entry.Value, 1)).Take(MaximumEntries);

    private static IEnumerable<KeyValuePair<string, object?>> Flatten(string path, object? value, int depth)
    {
        if (value is not IDictionary group || depth >= MaximumDepth) return [KeyValuePair.Create(path, value)];
        return group.Keys.Cast<object>().SelectMany(key => Flatten(
            string.Create(CultureInfo.InvariantCulture, $"{path}.{key}"), group[key], depth + 1));
    }

    /// <summary>The YAML reader gives every scalar as text: the kind of the setting says what it is. What does not fit stays
    /// text, for the validator to refuse.</summary>
    private static JsonElement ToJson(string key, object? value)
    {
        var kind = QualitySettingsCatalog.Find(key)?.Kind;
        return value switch
        {
            null => JsonSerializer.SerializeToElement<object?>(null),
            string text when kind is QualitySettingKind.Percentage or QualitySettingKind.Count
                && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                && double.IsFinite(number) => JsonSerializer.SerializeToElement(number),
            string text when kind == QualitySettingKind.Switch && bool.TryParse(text, out var on) => JsonSerializer.SerializeToElement(on),
            string text => JsonSerializer.SerializeToElement(text),
            IDictionary => JsonSerializer.SerializeToElement(new Dictionary<string, string>()),
            IEnumerable list => JsonSerializer.SerializeToElement(list.Cast<object?>().Take(MaximumEntries).Select(item => item as string)),
            _ => JsonSerializer.SerializeToElement(Convert.ToString(value, CultureInfo.InvariantCulture))
        };
    }
}

/// <summary>What <see cref="PipelineQualitySettings.Read"/> gives: the level, null when the pipeline changes nothing, and one
/// message per refused value of the block, which then applies nothing.</summary>
public sealed record PipelineQualityReading(QualitySettingsLevel? Level, IReadOnlyList<string> Errors);
