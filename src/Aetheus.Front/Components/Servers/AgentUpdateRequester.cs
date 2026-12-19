// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Servers;

/// <summary>Confirms installed and target agent versions before requesting an update for one
/// server. Shared by the server Tools menu and the Overview update action.</summary>
internal sealed class AgentUpdateRequester(
    ApiClient api,
    OmniDialogService dialog,
    NotifyHelper toast,
    IStringLocalizer<AppStrings> localizer)
{
    /// <summary>Asks for the update; the queued request, or null when declined or refused.</summary>
    internal async Task<AgentUpdateResponse?> RequestAsync(ServerDetailDto server)
    {
        ArgumentNullException.ThrowIfNull(server);
        var targetVersion = server.AgentCompatibility?.TargetVersion
            ?? server.AgentUpdateRequest?.TargetVersion
            ?? localizer["Unknown"].Value;
        // ADR-062, amendment of 2026-12-16: the backend refuses a release built with another scanner manifest; said here
        // with both manifests rather than as a bare failure.
        if (server.AgentCompatibility is { Reason: AgentCompatibilityReason.ScannerManifestDiffers } differs)
        {
            toast.Error(
                "Error", "AgentCompatibilityReason_ScannerManifestDiffers",
                targetVersion, differs.TargetScannerManifestSha256 ?? string.Empty, differs.BackendScannerManifestSha256);
            return null;
        }
        var question = string.Format(localizer["UpdateAgentConfirm"], server.Name, server.AgentVersion, targetVersion);
        if (server.AgentCompatibility is { Reason: AgentCompatibilityReason.ScannerManifestUnknown } unknown)
            question = $"{string.Format(localizer["UpdateAgentScannerManifestUnknown"], targetVersion,
                unknown.TargetScannerManifestSha256 ?? localizer["None"].Value, unknown.BackendScannerManifestSha256)} {question}";
        // R-20: an unsigned release is deployable; the confirmation says it before the update is queued.
        if (server.AgentCompatibility?.TargetReleaseUnsigned == true)
            question = $"{string.Format(localizer["AgentReleaseUnsigned_Target"], targetVersion)} {question}";
        var confirmed = await dialog.Confirm(
            question,
            localizer["UpdateAgent"],
            new OmniConfirmOptions { OkButtonText = localizer["Update"], CancelButtonText = localizer["GoBack"] });
        if (confirmed != true) return null;

        // No AlreadyUpToDate branch any more: the per-server action queues the update whatever version
        // the agent reports, so this only ever comes back queued or failed. Reinstalling a current agent
        // is a repair, and refusing it made the click do nothing on the one server being repaired.
        var result = await api.Servers.UpdateAgentAsync(server.Id);
        if (result is null)
        {
            toast.Error("Error", "UpdateAgentFailed");
            return null;
        }
        toast.Success("UpdateAgent", "UpdateAgentQueued", server.Name);
        return result;
    }
}
