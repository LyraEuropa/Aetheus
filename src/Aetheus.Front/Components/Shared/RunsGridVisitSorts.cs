// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;

namespace Aetheus.Front.Components.Shared;

/// <summary>
/// D23-1: the sort chosen in each runs list on screen in this tab, by preference key. It lasts until the list is opened
/// again or the page reloaded, and never leaves the tab: the preference store gives it back with every state the server
/// answers, so a filter changed on another device does not undo the sort being looked at.
/// </summary>
public sealed class RunsGridVisitSorts
{
    private readonly ConcurrentDictionary<string, string> _sorts = new(StringComparer.Ordinal);

    /// <summary>The sorts chosen since the list was opened, as JSON; null when there is none.</summary>
    internal string? Current(string preferenceKey) => _sorts.GetValueOrDefault(preferenceKey);

    internal void Set(string preferenceKey, string? sorts)
    {
        if (sorts is null)
            _sorts.TryRemove(preferenceKey, out _);
        else
            _sorts[preferenceKey] = sorts;
    }
}
