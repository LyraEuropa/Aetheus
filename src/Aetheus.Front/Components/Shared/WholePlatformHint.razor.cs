// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Shared;

/// <summary>
/// Shown by the empty list of a resource that may belong to no organization (ORG25-2): those are listed only with every
/// organization chosen, and only to a site Admin.
/// </summary>
public partial class WholePlatformHint
{
    [Inject] private ActiveOrganizationService Orgs { get; set; } = default!;
    [Inject] private AuthStateProvider Auth { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
}
