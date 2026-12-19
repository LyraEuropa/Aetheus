// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text;

namespace Aetheus.Front.Components.Projects;

/// <summary>
/// D19-8: the search of the projects page runs on the client, on the list already loaded, so it answers at every key
/// without a round trip. A term matches when every one of its words is found in one of the searched texts, ignoring case
/// and accents ("deploiement" finds "Déploiement", "IK" finds "Ikeiros").
/// </summary>
internal static class ProjectSearchMatcher
{
    /// <summary>The text in lowercase without accents: what two spellings of the same word have in common.</summary>
    internal static string Fold(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var folded = new StringBuilder(text.Length);
        foreach (var character in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark) continue;
            folded.Append(char.ToLowerInvariant(character));
        }
        return folded.ToString();
    }

    /// <summary>True when <paramref name="term"/> is empty, or each of its words is in the name or the description.</summary>
    internal static bool Matches(string? term, string? name, string? description)
    {
        var words = Fold(term).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return true;
        var foldedName = Fold(name);
        var foldedDescription = Fold(description);
        return words.All(word => foldedName.Contains(word, StringComparison.Ordinal)
                                 || foldedDescription.Contains(word, StringComparison.Ordinal));
    }
}
