// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Front.Components.Shared;

/// <summary>The "online" counter and its help; see the razor file: a number in every state but unavailable.</summary>
public partial class OnlineAudienceValue
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    /// <summary>The distinct visitors seen in the window; read only when <see cref="State"/> is measured.</summary>
    [Parameter] public int? Count { get; set; }

    [Parameter] public OnlineAudienceState State { get; set; }

    /// <summary>When the last audience event was ingested (UTC), told in the help of the counter.</summary>
    [Parameter] public DateTime? LastEventAt { get; set; }

    /// <summary>Write « En ligne, 3 visiteurs » instead of the bare number (a tile, not a grid cell), a
    /// measured zero included (O-14: « En ligne, 0 visiteur »).</summary>
    [Parameter] public bool Labeled { get; set; }

    /// <summary>Draw the « ? » help; the dashboard's monitored applications grid hides it (user request 2026-11-10).</summary>
    [Parameter] public bool ShowHelp { get; set; } = true;

    private string CountText => Labeled
        ? string.Format(System.Globalization.CultureInfo.CurrentCulture, L[LabeledKey], Count ?? 0)
        : (Count ?? 0).ToString(System.Globalization.CultureInfo.CurrentCulture);

    /// <summary>Zero and one have their own wording (French writes « 0 visiteur », English "0 visitors").</summary>
    private string LabeledKey => (Count ?? 0) switch
    {
        0 => "OnlineUsersZero",
        1 => "OnlineUsersOne",
        _ => "OnlineUsers"
    };

    /// <summary>The help of a counter that is not measured says why; a measured one says when the last data
    /// arrived, so a zero between two visits has its starting point too.</summary>
    private string HelpText => (OnlineAudienceText.UnmeasuredHint(L, State, LastEventAt)
            ?? OnlineAudienceText.LastEventText(L, LastEventAt)) is { } detail
        ? $"{L["OnlineUsersHelp"]} {detail}"
        : L["OnlineUsersHelp"];
}
