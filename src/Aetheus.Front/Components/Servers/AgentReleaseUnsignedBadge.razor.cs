// SPDX-License-Identifier: EUPL-1.2
using LyraEuropa.Blazor.Components;

namespace Aetheus.Front.Components.Servers;

/// <summary>
/// The "Non signé" badge (R-20, ADR-063 as amended): an agent release whose archive carries no signature is installed
/// on its size and SHA-256 alone, and says so wherever it appears. Without <see cref="TargetVersion"/> it marks the
/// installed agent; with it, the release offered.
/// </summary>
public partial class AgentReleaseUnsignedBadge
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    /// <summary>The version offered when the badge marks the release about to be deployed; null for the installed
    /// agent.</summary>
    [Parameter] public string? TargetVersion { get; set; }

    internal string Explanation => TargetVersion is null
        ? L["AgentReleaseUnsigned_Installed"]
        : string.Format(L["AgentReleaseUnsigned_Target"], TargetVersion);
}
