// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Organizations;

/// <summary>
/// O-21 review: what the caller may change on a member, given by the controller from the caller's rights and asked by
/// <see cref="IOrganizationService"/> about the member it writes, read once and, when an Owner is demoted or removed,
/// under the owners lock: giving or taking the Owner level, and taking every role a removed member holds.
/// </summary>
/// <param name="MayTouchOwnerLevelAsync">True when the caller may give or take the Owner level (Organization Admin).</param>
/// <param name="MayTakeRolesOfAsync">True when the caller may take every role the user holds for the organization.</param>
public sealed record MemberChangeAuthority(
    Func<CancellationToken, Task<bool>> MayTouchOwnerLevelAsync,
    Func<int, CancellationToken, Task<bool>> MayTakeRolesOfAsync)
{
    /// <summary>A caller holding every right on the organization (the site Admin, a test).</summary>
    public static MemberChangeAuthority Unrestricted { get; } = new(_ => Task.FromResult(true), (_, _) => Task.FromResult(true));
}
