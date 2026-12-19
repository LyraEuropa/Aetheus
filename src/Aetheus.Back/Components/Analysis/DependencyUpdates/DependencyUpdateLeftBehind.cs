// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Analysis.DependencyUpdates;

/// <summary>
/// What a bump could not move along with the package (for example the .NET servicing packages nuget.org does not publish at the new
/// patch, named in <see cref="DependencyBump.DependencyBumpResult.Reason"/>). It is written in the bot's commit message and kept at the end
/// of the update's reason by every later step (CI, QA, merge, candidate, needs attention), so the notices of the update say which
/// packages stayed behind. There is no column for it: the reason is the only text the update carries from one step to the next.
/// </summary>
internal static class DependencyUpdateLeftBehind
{
    /// <summary>Starts the note in the update's reason; everything after it is the note.</summary>
    internal const string Marker = "Left behind: ";

    private const int MaxNoteLength = 1024;

    /// <summary>The note for a bump's reason, or null when the bump left nothing behind (the reason may be empty or absent).</summary>
    internal static string? Note(string? bumpReason)
    {
        if (string.IsNullOrWhiteSpace(bumpReason)) return null;
        var note = Marker + bumpReason.Trim();
        return note.Length <= MaxNoteLength ? note : note[..MaxNoteLength];
    }

    /// <summary>The note carried by an update's reason, or null.</summary>
    internal static string? Of(string? reason)
    {
        var at = reason?.IndexOf(Marker, StringComparison.Ordinal) ?? -1;
        return at < 0 ? null : reason![at..];
    }

    /// <summary>An update's reason without its note (null when nothing else is left).</summary>
    internal static string? Without(string? reason)
    {
        var at = reason?.IndexOf(Marker, StringComparison.Ordinal) ?? -1;
        if (at < 0) return reason;
        var rest = reason![..at].TrimEnd();
        return rest.Length == 0 ? null : rest;
    }

    /// <summary>A new reason that keeps <paramref name="note"/> at its end, the whole within <paramref name="maxLength"/>: the text is
    /// cut, never the note.</summary>
    internal static string? Keep(string? text, string? note, int maxLength)
    {
        if (note is null) return text is null || text.Length <= maxLength ? text : text[..maxLength];
        if (string.IsNullOrWhiteSpace(text)) return note;
        var room = Math.Max(0, maxLength - note.Length - 1);
        return $"{(text.Length <= room ? text : text[..room])} {note}";
    }
}
