// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Organizations;

/// <summary>The <see cref="Aetheus.Shared.Components.Shared.ApiError.Code"/> of a refused organization or
/// membership change, which the front says in the user's language.</summary>
public static class OrganizationErrorCodes
{
    /// <summary>The change would remove or demote the organization's last Owner (409, M6).</summary>
    public const string LastOwner = "OrganizationLastOwner";

    /// <summary>The caller would give or take the Owner level (Organization Admin) without holding every organization
    /// administration key and every other right that level gives on that organization itself (403, O-21).</summary>
    public const string OwnerLevelNeedsFullAdministration = "OrganizationOwnerLevelNeedsFullAdministration";

    /// <summary>The organization still owns projects, servers or other resources, which are never deleted with it (409, O-21).</summary>
    public const string StillOwnsResources = "OrganizationStillOwnsResources";

    /// <summary>The caller would give, take, write or delete a role, or give or take a membership level, carrying permissions
    /// it does not hold itself on the organization (403, O-21): nobody gives nor takes more than it holds.</summary>
    public const string RoleRightsNotHeld = "OrganizationRoleRightsNotHeld";

    /// <summary>The member holds a role carrying permissions the caller does not hold itself on the organization, and a
    /// removal takes every role it holds there (403, O-21).</summary>
    public const string MemberHoldsRightsNotHeld = "OrganizationMemberHoldsRightsNotHeld";

    /// <summary>The organization the site is limited to is not one the caller may choose: it left it, or never belonged to
    /// it (403, ORG25-1). The front reads its organizations again and leaves the choice.</summary>
    public const string SelectionRefused = "OrganizationSelectionRefused";

    /// <summary>The new resource names no organization, none is chosen and the caller may create it in several (400,
    /// ORG25-2): the form asks for it, the server never picks one silently.</summary>
    public const string OrganizationRequired = "OrganizationRequired";

    /// <summary>The new resource names no project (nor other owner) while an organization is chosen for the site (400,
    /// ORG25-2): it would belong to the whole platform and be missing from the organization the user looks at.</summary>
    public const string OwnerRequired = "OrganizationOwnerRequired";
}
