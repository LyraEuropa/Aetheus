// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Shared;

/// <summary>The title of a tab that counts what it holds: "label · N", the bare label at zero. One format for every
/// counted tab (the Quality page's Findings and Fixed tabs, the project overview's Constats tab).</summary>
public static class CountedTabTitle
{
    public static string For(string label, int count) => count > 0 ? $"{label} · {count:N0}" : label;
}
