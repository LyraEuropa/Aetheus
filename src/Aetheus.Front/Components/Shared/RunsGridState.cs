// SPDX-License-Identifier: EUPL-1.2
using System.Text;
using System.Text.Json;

namespace Aetheus.Front.Components.Shared;

/// <summary>
/// D23-1: a runs list always opens with the runs in progress first, so the sort a reader chose is no part of what is
/// saved for it, while its filters and widths are. LE saves a grid's state as one JSON value and has no option to leave
/// the sorts out: this class recognises the state of a runs grid and takes the sorts out of it, or puts some in.
/// </summary>
internal static class RunsGridState
{
    /// <summary>The start of the state key of every runs grid; the place it is shown at follows.</summary>
    internal const string StateKeyPrefix = "pipeline-runs";

    /// <summary>LE keeps a grid's state under this prefix and its state key. The prefix is the library's format.</summary>
    private const string LibraryPrefix = "omni.grid.";

    private const string SortsProperty = "sorts";

    /// <summary>The preference key LE keeps the grid of <paramref name="stateKey"/> under.</summary>
    internal static string PreferenceKey(string stateKey) => LibraryPrefix + stateKey;

    /// <summary>Whether a preference key is the state of a runs grid.</summary>
    internal static bool Owns(string preferenceKey) =>
        preferenceKey.StartsWith(LibraryPrefix + StateKeyPrefix, StringComparison.Ordinal);

    /// <summary>The sorts a saved state holds, as JSON; null when it holds none or is not a grid state.</summary>
    internal static string? SortsOf(string? state)
    {
        if (!TryParse(state, out var document))
            return null;
        using (document)
        {
            // A key written twice reads as its last value, as LE reads it.
            var sorts = document.RootElement.EnumerateObject().Where(IsSorts).Select(property => property.Value).LastOrDefault();
            return sorts.ValueKind == JsonValueKind.Array && sorts.GetArrayLength() > 0 ? sorts.GetRawText() : null;
        }
    }

    /// <summary>The state with <paramref name="sorts"/> (JSON) in place of its own, or with none when null. A value that is
    /// not a grid state is answered unchanged.</summary>
    internal static string? WithSorts(string? state, string? sorts)
    {
        if (!TryParse(state, out var document))
            return state;
        using (document)
        using (var buffer = new MemoryStream())
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                foreach (var property in document.RootElement.EnumerateObject().Where(property => !IsSorts(property)))
                    property.WriteTo(writer);
                if (sorts is not null)
                {
                    writer.WritePropertyName(SortsProperty);
                    writer.WriteRawValue(sorts);
                }
                writer.WriteEndObject();
            }
            return Encoding.UTF8.GetString(buffer.ToArray());
        }
    }

    private static bool IsSorts(JsonProperty property) =>
        string.Equals(property.Name, SortsProperty, StringComparison.OrdinalIgnoreCase);

    private static bool TryParse(string? state, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out JsonDocument? document)
    {
        document = null;
        if (state is null)
            return false;
        try
        {
            document = JsonDocument.Parse(state);
        }
        catch (JsonException)
        {
            // Not JSON: LE reads such a value as no state at all, so there is no sort to take out.
            return false;
        }
        if (document.RootElement.ValueKind == JsonValueKind.Object)
            return true;
        document.Dispose();
        document = null;
        return false;
    }
}
