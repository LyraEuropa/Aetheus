// SPDX-License-Identifier: EUPL-1.2
using LyraEuropa.Blazor.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests;

/// <summary>Read notifications from the real LyraOverlayService and reverse NotifyHelper
/// title/message mapping for summary and detail assertions.</summary>
internal static class LyraToastAssertions
{
    public static IReadOnlyList<RaisedToast> Toasts(this LyraOverlayService overlay) =>
        [.. overlay.Notifications.Select(notification => notification.Title is null
            ? new RaisedToast(notification.Severity, notification.Message, string.Empty)
            : new RaisedToast(notification.Severity, notification.Title, notification.Message))];

    public static IReadOnlyList<RaisedToast> Toasts(this IServiceProvider services) =>
        services.GetRequiredService<LyraOverlayService>().Toasts();

    /// <summary>Dismisses every toast, as a reader closing them would.</summary>
    public static void ClearToasts(this IServiceProvider services)
    {
        var overlay = services.GetRequiredService<LyraOverlayService>();
        foreach (var notification in overlay.Notifications.ToList())
            overlay.Dismiss(notification.Id);
    }
}
