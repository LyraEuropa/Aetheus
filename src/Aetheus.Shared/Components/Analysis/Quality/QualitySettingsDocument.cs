// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Aetheus.Shared.Components.Analysis.Quality;

/// <summary>What one level (platform, organization, project, pipeline) changes: its own values only. A setting that is not
/// here is inherited. Its values are always valid: only
/// <see cref="QualitySettingsValidator"/> and <see cref="FromJson"/> make one.</summary>
public sealed class QualitySettingsDocument
{
    public static QualitySettingsDocument Empty { get; } = new(new Dictionary<string, JsonElement>());

    internal QualitySettingsDocument(
        IReadOnlyDictionary<string, JsonElement> values, IReadOnlyDictionary<string, JsonElement>? unread = null)
    {
        Values = values;
        Unread = unread ?? new Dictionary<string, JsonElement>();
    }

    /// <summary>The values by key (<see cref="QualitySettingKeys"/>), in their canonical form.</summary>
    public IReadOnlyDictionary<string, JsonElement> Values { get; }

    /// <summary>What a stored text holds that this version of Aetheus cannot use, left by a later one before a return to this
    /// version: an unknown key, or a value it does not accept. It applies nothing and stays in the text.</summary>
    public IReadOnlyDictionary<string, JsonElement> Unread { get; }

    /// <summary>The stored text: one flat object, its keys in the order of the catalog, then the unread ones, so two equal
    /// documents have the same text.</summary>
    public string ToJson() => JsonSerializer.Serialize(QualitySettingsCatalog.Definitions
        .Where(definition => Values.ContainsKey(definition.Key))
        .Select(definition => KeyValuePair.Create(definition.Key, Values[definition.Key]))
        .Concat(Unread.OrderBy(value => value.Key, StringComparer.Ordinal))
        .ToDictionary(value => value.Key, value => value.Value));

    /// <summary>This document with what <paramref name="previous"/> holds unread, so that replacing a stored document loses
    /// none of it. A value written here wins over the unread one of its key.</summary>
    public QualitySettingsDocument KeepingUnreadOf(QualitySettingsDocument previous)
    {
        ArgumentNullException.ThrowIfNull(previous);
        return new(Values, previous.Unread.Where(value => !Values.ContainsKey(value.Key)).ToDictionary());
    }

    /// <summary>Reads a stored text back: what this version cannot use goes to <see cref="Unread"/>. Never for a document
    /// received from a user, which <see cref="QualitySettingsValidator.TryRead"/> reads strictly.</summary>
    public static QualitySettingsDocument FromJson([StringSyntax(StringSyntaxAttribute.Json)] string json) =>
        ReadStored(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json) ?? []);

    /// <summary>The keys whose value differs from the one of <paramref name="other"/>, present or absent.</summary>
    public IReadOnlyList<string> ChangedKeys(QualitySettingsDocument other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return [.. QualitySettingsCatalog.Definitions.Select(definition => definition.Key).Where(key =>
            Values.TryGetValue(key, out var mine) != other.Values.TryGetValue(key, out var theirs)
            || (Values.ContainsKey(key) && !JsonElement.DeepEquals(mine, theirs)))];
    }

    /// <summary>Reads a stored text: a key or a value this version does not accept is set aside instead of refused. The
    /// order is not checked, the merge puts the limits in order.</summary>
    private static QualitySettingsDocument ReadStored(IEnumerable<KeyValuePair<string, JsonElement>> values)
    {
        var read = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var unread = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            if (QualitySettingsCatalog.Find(key) is { } definition
                && QualitySettingValueReader.Read(definition, value, out var canonical) is null)
                read[key] = canonical;
            else
                unread[key] = value;
        }
        return new(read, unread);
    }
}
