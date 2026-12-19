// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Aetheus.Front.Components.Shared;

/// <summary>Reads text that may or may not be JSON (audit details, log attributes) without throwing.</summary>
public static class JsonText
{
    /// <summary>
    /// Parses <paramref name="text"/> as a JSON document. System.Text.Json has no exception-free validation,
    /// so the one expected failure, text that is not JSON, is turned into <c>false</c> here; the caller owns
    /// (and disposes) the document on <c>true</c>.
    /// </summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out JsonDocument? document)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            document = null;
            return false;
        }
        try
        {
            document = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            document = null;
            return false;
        }
    }
}
