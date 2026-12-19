// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Organizations;

/// <summary>The <see cref="Aetheus.Shared.Components.Shared.ApiError.Code"/> of a refused organization or
/// membership change, which the front says in the user's language.</summary>
public static class OrganizationErrorCodes
{
    /// <summary>The change would remove or demote the organization's last Owner (409, M6).</summary>
    public const string LastOwner = "OrganizationLastOwner";

    /// <summary>The caller would give or take the Owner level (Organization Admin) without holding every organization
    /// administration key on that organization itself (403, O-21): it would give more than it holds.</summary>
    public const string OwnerLevelNeedsFullAdministration = "OrganizationOwnerLevelNeedsFullAdministration";

    /// <summary>The organization still owns projects, servers or other resources, which are never deleted with it (409, O-21).</summary>
    public const string StillOwnsResources = "OrganizationStillOwnsResources";

    /// <summary>The caller would give, take, write or delete a role carrying permissions it does not hold itself on the
    /// organization (403, O-21): it would give more than it holds.</summary>
    public const string RoleRightsNotHeld = "OrganizationRoleRightsNotHeld";

    /// <summary>The member holds a role carrying permissions the caller does not hold itself on the organization, and a
    /// removal takes every role it holds there (403, O-21).</summary>
    public const string MemberHoldsRightsNotHeld = "OrganizationMemberHoldsRightsNotHeld";
}
