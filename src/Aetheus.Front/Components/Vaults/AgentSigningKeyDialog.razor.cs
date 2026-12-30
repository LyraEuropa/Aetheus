// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Vaults;

/// <summary>Shows the public half of a freshly generated agent release signing key pair (ADR-063): the entry for
/// <c>trusted-agent-release-keys.json</c> and the key id, each with a copy button (<c>LyraCodeBlock</c>). It holds no
/// private key: the server stored that in the vault and never returns it. A vault owned by a project, an environment or
/// a server carries a warning: the scripts of the pipelines of that scope can read its secrets.</summary>
public partial class AgentSigningKeyDialog
{
    [Parameter, EditorRequired] public AgentSigningKeyDto Key { get; set; } = default!;

    /// <summary>The name of the project, environment or server that owns the vault, null for a global vault.</summary>
    [Parameter] public string? OwnerName { get; set; }

    [Inject] private LyraDialogService Dialog { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    /// <summary>The narrowest owner of the vault (server, then environment, then project), null when it has none.</summary>
    internal static string? OwnerLabel(OwnedResourceDto? vault) =>
        vault?.ProjectServerName ?? vault?.EnvironmentName ?? vault?.ProjectName;

    internal static Task OpenAsync(LyraDialogService dialog, IStringLocalizer<AppStrings> localizer, AgentSigningKeyDto key, string? ownerName = null) =>
        dialog.OpenAsync<AgentSigningKeyDialog>(
            localizer["AgentSigningKeyDialogTitle"].Value,
            new Dictionary<string, object?> { [nameof(Key)] = key, [nameof(OwnerName)] = ownerName },
            new LyraDialogOptions { Width = "640px", AutoFocusFirstElement = false });
}
