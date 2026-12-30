// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text.Json;

namespace Aetheus.Shared.Components.Analysis.Quality;

/// <summary>Reads one value of a setting: its type, its bounds and its canonical form. Shared by the strict reading
/// (<see cref="QualitySettingsValidator"/>) and the one of a stored text (<see cref="QualitySettingsDocument.FromJson"/>).</summary>
internal static class QualitySettingValueReader
{
    internal const int MaximumPatterns = 100;
    internal const int MaximumPatternLength = 300;

    /// <summary>The error of the value, or null with its canonical form.</summary>
    internal static QualitySettingError? Read(QualitySettingDefinition definition, JsonElement value, out JsonElement canonical)
    {
        canonical = value;
        switch (definition.Kind)
        {
            case QualitySettingKind.Percentage or QualitySettingKind.Count:
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number)
                    || (definition.Kind == QualitySettingKind.Count && double.IsFinite(number) && number != Math.Floor(number)))
                    return WrongType(definition);
                if (!(number >= definition.Minimum && number <= definition.Maximum))
                    return OutOfBounds(definition, value.GetRawText());
                canonical = JsonSerializer.SerializeToElement(number);
                return null;
            case QualitySettingKind.Grade:
                var grade = TextOf(value)?.Trim().ToUpperInvariant();
                if (grade is not ("A" or "B" or "C" or "D" or "E" or "F")) return WrongType(definition);
                canonical = JsonSerializer.SerializeToElement(grade);
                return null;
            case QualitySettingKind.Switch:
                return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? null : WrongType(definition);
            default:
                return ReadPatterns(definition, value, out canonical);
        }
    }

    private static QualitySettingError? ReadPatterns(QualitySettingDefinition definition, JsonElement value, out JsonElement canonical)
    {
        canonical = value;
        if (value.ValueKind != JsonValueKind.Array) return WrongType(definition);
        var texts = value.EnumerateArray().Select(TextOf).ToList();
        if (texts.Contains(null)) return WrongType(definition);
        var patterns = texts.Select(text => text!.Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (patterns.Count > MaximumPatterns || patterns.Any(pattern => pattern.Length is 0 or > MaximumPatternLength))
            return new(definition.Key, QualitySettingError.InvalidList,
                new Dictionary<string, string> { ["items"] = Text(MaximumPatterns), ["length"] = Text(MaximumPatternLength) },
                $"{definition.Key} takes at most {MaximumPatterns} patterns of 1 to {MaximumPatternLength} characters.");
        canonical = JsonSerializer.SerializeToElement(patterns);
        return null;
    }

    /// <summary>The text of a JSON string; null for another kind, or for half a surrogate pair, which is no text.</summary>
    private static string? TextOf(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return null;
        try
        {
            return value.GetString();
        }
        // The only way System.Text.Json says it: there is no TryGetString.
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static QualitySettingError WrongType(QualitySettingDefinition definition) =>
        new(definition.Key, QualitySettingError.WrongType,
            new Dictionary<string, string> { ["kind"] = definition.Kind.ToString() },
            $"{definition.Key} must be {definition.Kind switch
            {
                QualitySettingKind.Percentage => "a number",
                QualitySettingKind.Count => "a whole number",
                QualitySettingKind.Grade => "a grade from A to F",
                QualitySettingKind.Switch => "true or false",
                _ => "a list of path patterns"
            }}.");

    private static QualitySettingError OutOfBounds(QualitySettingDefinition definition, string actual) =>
        new(definition.Key, QualitySettingError.OutOfBounds,
            new Dictionary<string, string>
            {
                ["minimum"] = Text(definition.Minimum),
                ["maximum"] = Text(definition.Maximum),
                ["actual"] = actual
            },
            $"{definition.Key} must be between {Text(definition.Minimum)} and {Text(definition.Maximum)}, not {actual}.");

    private static string Text(double value) => value.ToString(CultureInfo.InvariantCulture);
}
