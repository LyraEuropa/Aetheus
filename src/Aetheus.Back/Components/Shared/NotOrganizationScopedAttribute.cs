// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Shared;

/// <summary>
/// Says why an endpoint ignores the organization chosen for the site (ORG25-1): its data belongs to the platform or to
/// the account, not to an organization. The choice is then not even checked. The guard test
/// <c>OrganizationSelectionCoverageTests</c> requires it, with its reason, on every list the choice does not narrow.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class NotOrganizationScopedAttribute(string reason) : Attribute
{
    public string Reason { get; } = reason;
}
