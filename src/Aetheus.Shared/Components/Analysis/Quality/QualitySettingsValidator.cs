// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;

namespace Aetheus.Shared.Components.Analysis.Quality;

/// <summary>The one reader of quality settings, for the API, the screen, the file and the pipeline (PLAN-004). It is
/// strict: an unknown key, a wrong type, a value out of bounds or limits in the wrong order are errors, one each, and one
/// error is enough to give no document.</summary>
public static class QualitySettingsValidator
{
    public const int MaximumPatterns = QualitySettingValueReader.MaximumPatterns;
    public const int MaximumPatternLength = QualitySettingValueReader.MaximumPatternLength;

    /// <summary>Reads the values by key. Returns every error; the document is null as soon as there is one.</summary>
    public static IReadOnlyList<QualitySettingError> TryRead(
        IEnumerable<KeyValuePair<string, JsonElement>> values, out QualitySettingsDocument? document)
    {
        ArgumentNullException.ThrowIfNull(values);
        var errors = new List<QualitySettingError>();
        var read = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            if (QualitySettingsCatalog.Find(key) is not { } definition)
                errors.Add(Unknown(key));
            else if (QualitySettingValueReader.Read(definition, value, out var canonical) is { } error)
                errors.Add(error);
            else
                read[key] = canonical;
        }
        // The limit of the A is left out: one set past the limits under it brings them back to it (QualitySettingsMerge).
        foreach (var scale in QualitySettingsCatalog.Scales)
            errors.AddRange(OrderErrors(scale, scale.Keys.Skip(1), read));
        foreach (var pair in QualitySettingsCatalog.Pairs)
            errors.AddRange(OrderErrors(pair, pair.Keys, read));
        document = errors.Count == 0 ? new QualitySettingsDocument(read) : null;
        return errors;
    }

    /// <summary>The limits this level writes itself must be in order.</summary>
    private static IEnumerable<QualitySettingError> OrderErrors(
        QualityScaleDefinition scale, IEnumerable<string> keys, Dictionary<string, JsonElement> read)
    {
        var written = keys.Where(read.ContainsKey).ToList();
        foreach (var (better, worse) in written.Zip(written.Skip(1)))
        {
            if (!scale.IsStricter(QualitySettingsCatalog.Rank(read[worse]), QualitySettingsCatalog.Rank(read[better]))) continue;
            var direction = scale.HigherIsBetter ? "atMost" : "atLeast";
            var limit = read[better].ToString();
            yield return new(worse, QualitySettingError.OutOfOrder,
                new Dictionary<string, string>
                {
                    ["other"] = better,
                    ["otherValue"] = limit,
                    ["actual"] = read[worse].ToString(),
                    ["direction"] = direction
                },
                $"{worse} must be at {(scale.HigherIsBetter ? "most" : "least")} {limit}, the value of {better}, not {read[worse]}.");
        }
    }

    private static QualitySettingError Unknown(string key)
    {
        var parts = key.Split('.');
        IReadOnlyList<string> expected = [];
        for (var depth = parts.Length; depth >= 0 && expected.Count == 0; depth--)
        {
            var prefix = string.Concat(parts.Take(depth).Select(part => part + "."));
            expected = [.. QualitySettingsCatalog.Definitions
                .Where(definition => definition.Key.StartsWith(prefix, StringComparison.Ordinal))
                .Select(definition => definition.Key[prefix.Length..].Split('.')[0])
                .Distinct(StringComparer.Ordinal)];
        }
        var names = string.Join(", ", expected);
        var shown = key.Length > 100 ? key[..100] : key;
        return new(shown, QualitySettingError.UnknownKey, new Dictionary<string, string> { ["expected"] = names },
            $"{shown} is not a quality setting. Possible here: {names}.");
    }
}
