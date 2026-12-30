// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Shared;

public partial class NotificationListDialog
{
    [Inject] private LyraDialogService Dialog { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    [Parameter] public IReadOnlyList<LyraNotificationMessage> Messages { get; set; } = [];

    private static LyraSeverity AlertSeverity(LyraSeverity severity) => severity switch
    {
        LyraSeverity.Success => LyraSeverity.Success,
        LyraSeverity.Warning => LyraSeverity.Warning,
        LyraSeverity.Danger => LyraSeverity.Danger,
        _ => LyraSeverity.Info
    };
}
