// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Servers.ServerDetailSections;

public partial class ServerPropertiesSection
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private PermissionService Permissions { get; set; } = default!;

    [Parameter, EditorRequired] public ServerDetailDto Server { get; set; } = default!;

    private ServerRebootScheduleCard? _rebootCard;

    private bool CanWrite => Permissions.CanWrite(ResourceType.Server, Server.Id);

    // The page can be opened directly, before the permissions are read: the form shows once they are.
    protected override void OnInitialized() => Permissions.OnPermissionsChanged += OnPermissionsChanged;

    private void OnPermissionsChanged() => InvokeAsync(StateHasChanged);

    public void Dispose() => Permissions.OnPermissionsChanged -= OnPermissionsChanged;

    /// <summary>O-20: the server's own fields follow the loader live; the reboot schedule card is read again when a
    /// task of the server ends.</summary>
    internal Task HandleTaskCompletedAsync(TaskCompletedNotification _) =>
        _rebootCard?.ReloadAsync() ?? Task.CompletedTask;
}
