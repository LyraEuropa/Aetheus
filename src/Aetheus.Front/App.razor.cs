// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front;

/// <summary>
/// The application root: LE's theme scope following the user's appearance, around the overlay host and the router.
/// </summary>
public partial class App
{
    internal const string ThemeScopeId = "app-theme-scope";

    /// <summary>The localStorage key of the snapshot LyraThemeScope writes and lyra-boot.js replays
    /// before the first frame (data-theme-snapshot-key in index.html).</summary>
    internal const string ThemeSnapshotKey = "aetheus:theme";

    private static readonly LyraNotificationOptions NotificationOptions = new(ShowCountdown: true, Group: true);

    [Inject] private LyraOverlayService Overlays { get; set; } = default!;
}
