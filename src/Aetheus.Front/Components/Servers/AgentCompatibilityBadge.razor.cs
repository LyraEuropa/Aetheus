// SPDX-License-Identifier: EUPL-1.2
using OmniEurope.Blazor.Components;

namespace Aetheus.Front.Components.Servers;

public partial class AgentCompatibilityBadge
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Parameter] public AgentCompatibilityDto? Value { get; set; }

    /// <summary>The icons of the status counts in the Servers page header: Upgrade for a recommended update.</summary>
    private static OmniIconName IconFor(AgentCompatibilityStatus status) => status switch
    {
        AgentCompatibilityStatus.UpToDate => OmniIconName.Check,
        AgentCompatibilityStatus.UpdateRecommended => OmniIconName.Upgrade,
        AgentCompatibilityStatus.UpdateRequired => OmniIconName.Warning,
        AgentCompatibilityStatus.UpdatesUnavailable => OmniIconName.Info,
        AgentCompatibilityStatus.ScannerManifestIncompatible => OmniIconName.Warning,
        _ => OmniIconName.Question
    };

    private static OmniTone BadgeVariantFor(AgentCompatibilityStatus status) => status switch
    {
        AgentCompatibilityStatus.UpToDate => OmniTone.Success,
        AgentCompatibilityStatus.UpdateRecommended => OmniTone.Warning,
        AgentCompatibilityStatus.UpdateRequired => OmniTone.Danger,
        AgentCompatibilityStatus.UpdatesUnavailable => OmniTone.Warning,
        AgentCompatibilityStatus.ScannerManifestIncompatible => OmniTone.Danger,
        _ => OmniTone.Neutral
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
