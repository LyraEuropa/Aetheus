// SPDX-License-Identifier: EUPL-1.2

using LyraEuropa.Blazor.Components;

namespace Aetheus.Front.Components.Shared;

public partial class ReleaseStatusBadge
{
    private LyraTone Variant => Status switch
    {
        ReleaseStatus.Detected or ReleaseStatus.Promoted => LyraTone.Accent,
        ReleaseStatus.Building => LyraTone.Warning,
        ReleaseStatus.Published or ReleaseStatus.Deployed => LyraTone.Success,
        ReleaseStatus.Failed => LyraTone.Danger,
        _ => LyraTone.Neutral
    };

    /// <summary>One icon per status, text without number (recette R-59): Close, Reset and Sync are the ones the
    /// pipeline run statuses already use for failed, rolled back and running.</summary>
    private LyraIconName StatusIcon => Status switch
    {
        ReleaseStatus.Detected => LyraIconName.Search,
        ReleaseStatus.Building => LyraIconName.Sync,
        ReleaseStatus.Published => LyraIconName.CloudArrowUp,
        ReleaseStatus.Failed => LyraIconName.Close,
        ReleaseStatus.RolledBack => LyraIconName.Reset,
        ReleaseStatus.Promoted => LyraIconName.ArrowUp,
        ReleaseStatus.Deployed => LyraIconName.RocketLaunch,
        ReleaseStatus.Superseded => LyraIconName.Swap,
        ReleaseStatus.Archived => LyraIconName.Archive,
        _ => LyraIconName.Question
    };

    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    [Parameter, EditorRequired] public ReleaseStatus Status { get; set; }
    [Parameter] public string? Class { get; set; }

    /// <summary>Only Superseded, Deployed (D38) and Archived (D2: what was deleted, what stays) carry an
    /// explanation; the others read for themselves.</summary>
    private string? Help => Status is ReleaseStatus.Superseded or ReleaseStatus.Deployed or ReleaseStatus.Archived
        ? L[$"ReleaseStatusHelp_{Status}"].Value
        : null;
}
