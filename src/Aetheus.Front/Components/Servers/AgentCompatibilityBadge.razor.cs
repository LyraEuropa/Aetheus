// SPDX-License-Identifier: EUPL-1.2
using LyraEuropa.Blazor.Components;

namespace Aetheus.Front.Components.Servers;

public partial class AgentCompatibilityBadge
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Parameter] public AgentCompatibilityDto? Value { get; set; }

    /// <summary>The icons of the status counts in the Servers page header: Upgrade for a recommended update.</summary>
    private static LyraIconName IconFor(AgentCompatibilityStatus status) => status switch
    {
        AgentCompatibilityStatus.UpToDate => LyraIconName.Check,
        AgentCompatibilityStatus.UpdateRecommended => LyraIconName.Upgrade,
        AgentCompatibilityStatus.UpdateRequired => LyraIconName.Warning,
        AgentCompatibilityStatus.UpdatesUnavailable => LyraIconName.Info,
        AgentCompatibilityStatus.ScannerManifestIncompatible => LyraIconName.Warning,
        _ => LyraIconName.Question
    };

    private static LyraTone BadgeVariantFor(AgentCompatibilityStatus status) => status switch
    {
        AgentCompatibilityStatus.UpToDate => LyraTone.Success,
        AgentCompatibilityStatus.UpdateRecommended => LyraTone.Warning,
        AgentCompatibilityStatus.UpdateRequired => LyraTone.Danger,
        AgentCompatibilityStatus.UpdatesUnavailable => LyraTone.Warning,
        AgentCompatibilityStatus.ScannerManifestIncompatible => LyraTone.Danger,
        _ => LyraTone.Neutral
    };

    /// <summary>The tooltip: the state, or for a scanner manifest incompatibility (ADR-062, amendment of 2026-12-16)
    /// the reason, naming the release, the manifest it declares (signed or not) and the backend's.</summary>
    private string Title(AgentCompatibilityDto value) => value.Reason switch
    {
        AgentCompatibilityReason.ScannerManifestDiffers => string.Format(
            L["AgentCompatibilityReason_ScannerManifestDiffers"], value.TargetVersion,
            value.TargetScannerManifestSha256, value.BackendScannerManifestSha256),
        AgentCompatibilityReason.ScannerManifestUnknown => string.Format(
            L["AgentCompatibilityReason_ScannerManifestUnknown"], value.TargetVersion, value.BackendScannerManifestSha256,
            value.TargetScannerManifestSha256 ?? L["None"].Value),
        _ => L[$"AgentCompatibility_{value.Status}"].Value
    };
}
