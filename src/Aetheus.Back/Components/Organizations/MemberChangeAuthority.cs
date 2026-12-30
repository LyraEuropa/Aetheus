// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Organizations;

/// <summary>
/// O-21 review: what the caller may change on a member, given by the controller from the caller's rights and asked by
/// <see cref="IOrganizationService"/> about the member it writes, read under the owners lock: taking the level the member
/// has, giving it another one, and taking every role a removed member holds.
/// </summary>
/// <param name="MayTakeLevelAsync">True when the caller may take that level from anyone: it holds every right the level
/// gives, or the level gives none beyond belonging.</param>
/// <param name="MayGiveLevelToAsync">True when the caller may give the user that level. Anyone but itself: same rule as
/// taking it. Itself: only a level whose rights it already holds, so nobody raises its own rights (AET-1).</param>
/// <param name="MayTakeRolesOfAsync">True when the caller may take every role the user holds for the organization.</param>
public sealed record MemberChangeAuthority(
    Func<OrganizationRole, CancellationToken, Task<bool>> MayTakeLevelAsync,
    Func<int, OrganizationRole, CancellationToken, Task<bool>> MayGiveLevelToAsync,
    Func<int, CancellationToken, Task<bool>> MayTakeRolesOfAsync)
{
    /// <summary>A caller holding every right on the organization (the site Admin, a test).</summary>
    public static MemberChangeAuthority Unrestricted { get; } = new(
        (_, _) => Task.FromResult(true), (_, _, _) => Task.FromResult(true), (_, _) => Task.FromResult(true));
}
