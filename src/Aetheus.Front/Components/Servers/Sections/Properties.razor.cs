// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Servers.Sections;

/// <summary>O-20: the section is read again when a task of this server ends.</summary>
public partial class Properties
{
    private Aetheus.Front.Components.Servers.ServerDetailSections.ServerPropertiesSection? _section;

    protected override Task HandleTaskCompletedNotificationAsync(
        Aetheus.Shared.Components.Tasks.TaskCompletedNotification notification) =>
        _section is null ? Task.CompletedTask : InvokeAsync(() => _section.HandleTaskCompletedAsync(notification));
}
