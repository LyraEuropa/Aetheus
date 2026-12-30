// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Servers.ServerDetailSections;

/// <summary>R15-8: orders the system package update of a Linux server now (the O-36 task, through
/// <c>POST api/servers/{id}/system-update</c>), after a confirmation, and follows the task it queued (progress, then
/// result and the last line of its log). The backend checks the right and refuses a busy server or packages being
/// installed; the refusal is shown as said.</summary>
public partial class ServerSystemUpdateCard : ComponentBase
{
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private LyraDialogService Dialog { get; set; } = default!;
    [Inject] private NotifyHelper Toast { get; set; } = default!;
    [Inject] private PermissionService Permissions { get; set; } = default!;

    [Parameter, EditorRequired] public ServerDetailDto Server { get; set; } = default!;

    private ServerTaskFollower? _follower;
    private bool _ordering;

    private bool Busy => _ordering || _follower?.State is ServerTaskFollowState.Requested or ServerTaskFollowState.Queued
        or ServerTaskFollowState.Running;

    /// <summary>Why the button is disabled, said under it; null when it may be used.</summary>
    internal string? DisabledReason
    {
        get
        {
            // R-11: the system upgrade permission, the one the endpoint checks (and the patch section's "Appliquer").
            if (!Permissions.Can(PermissionKeys.ServerSystemUpgrade, Server.Id)) return L["ServerSystemUpdateNoRight"].Value;
            if (!IsGranted) return L["ServerSystemUpdateNotGranted"].Value;
            return AgentOfflineGuard.IsOffline(Server) ? L["ServerSystemUpdateAgentOffline"].Value : null;
        }
    }

    private bool IsGranted => Server.AgentCapabilities.Contains(AgentCapabilities.HostSystemUpdate, StringComparer.Ordinal);

    // D23-5: the missing grant is given by reinstalling the agent from the add-agent wizard; the link is offered
    // only to a user who may open that page (Server Write, RouteAccessPolicy).
    private bool OffersAgentWizard => !IsGranted && Permissions.Can(PermissionKeys.ServerSystemUpgrade, Server.Id)
        && Permissions.CanWrite(ResourceType.Server);

    private async Task AskAsync()
    {
        if (DisabledReason is not null || Busy) return;
        var confirmed = await Dialog.Confirm(
            string.Format(L["ServerSystemUpdateConfirmMessage"], Server.Name),
            L["ServerSystemUpdateTitle"],
            new LyraConfirmOptions
            {
                OkButtonText = L["ServerSystemUpdateConfirmVerb"].Value,
                CancelButtonText = L["GoBack"].Value
            });
        if (confirmed != true) return;
        await OrderAsync();
    }

    internal async Task OrderAsync()
    {
        _ordering = true;
        _follower?.Expect(L["ServerSystemUpdateFollowTitle"]);
        try
        {
            var outcome = await Api.Servers.OrderSystemUpdateAsync(Server.Id);
            if (outcome.IsSuccess)
            {
                Toast.Success("TaskQueued");
            }
            else
            {
                _follower?.Forget();
                Toast.Refused(outcome, "ServerSystemUpdateRequestFailed");
            }
        }
        finally
        {
            _ordering = false;
        }
    }
}
