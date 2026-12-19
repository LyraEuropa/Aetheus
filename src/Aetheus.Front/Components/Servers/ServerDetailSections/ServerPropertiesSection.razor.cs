// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Servers.ServerDetailSections;

public partial class ServerPropertiesSection
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    [Parameter, EditorRequired] public ServerDetailDto Server { get; set; } = default!;

    private ServerRebootScheduleCard? _rebootCard;

    /// <summary>O-20: the server's own fields follow the loader live; the reboot schedule card is read again when a
    /// task of the server ends.</summary>
    internal Task HandleTaskCompletedAsync(TaskCompletedNotification _) =>
        _rebootCard?.ReloadAsync() ?? Task.CompletedTask;
}
