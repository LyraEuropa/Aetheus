// SPDX-License-Identifier: EUPL-1.2

using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;

namespace Aetheus.Front.Tests;

/// <summary>
/// Recette R3-41/R3-42: a zone shows one main action and keeps the others in a "More actions" menu,
/// whose entries only exist once the menu is open. These helpers open the menus the way a user does.
/// </summary>
internal static class MenuTestExtensions
{
    /// <summary>
    /// Opens the overflow menus one after the other (a disabled trigger stays shut) and returns the
    /// first menu entry whose names contain <paramref name="label"/>, or null when no opened menu has it.
    /// </summary>
    internal static IElement? FindMenuItem<TComponent>(this IRenderedComponent<TComponent> cut, string label)
        where TComponent : IComponent
    {
        IElement? Find() => cut.FindAll(".lyra-menu__item")
            .FirstOrDefault(entry => entry.Names().Contains(label, StringComparison.Ordinal));

        // A menu left open by an earlier call already lists its entries; clicking its trigger again would close it.
        if (Find() is { } open) return open;
        var count = cut.FindAll(".lyra-overflow-menu__trigger").Count;
        for (var index = 0; index < count; index++)
        {
            var trigger = cut.FindAll(".lyra-overflow-menu__trigger")[index];
            if (trigger.HasAttribute("disabled")) continue;
            // A menu already open was searched above: clicking its trigger would close it, and the wait for
            // its entries would then run to its full timeout for nothing.
            if (trigger.GetAttribute("aria-expanded") == "true") continue;
            cut.FindAll(".lyra-overflow-menu__trigger")[index].Click();
            if (WaitForEntries(cut) && Find() is { } item) return item;
            cut.FindAll(".lyra-overflow-menu__trigger")[index].Click();
        }

        return null;
    }

    // The entries of a menu just opened may render after an asynchronous step of the menu (CI under load:
    // the entry was still missing right after the click, BackupsRealtimeTests on candidate #2890). Waits
    // until the opened menu lists entries at all, briefly, then lets the caller look for its label: a
    // menu that lacks the label still answers null, without waiting for it. False when the opened menu
    // lists no entry at all (the wait ran out): the caller then has nothing to look for in it.
    private static bool WaitForEntries<TComponent>(IRenderedComponent<TComponent> cut)
        where TComponent : IComponent
    {
        try
        {
            cut.WaitForState(() => cut.FindAll(".lyra-menu__item").Count > 0, TimeSpan.FromSeconds(30));
            return true;
        }
        catch (Bunit.Extensions.WaitForHelpers.WaitForFailedException)
        {
            return false;
        }
    }
}
