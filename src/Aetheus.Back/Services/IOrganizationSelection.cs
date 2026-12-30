// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Services;

/// <summary>
/// The organization the current request (or realtime call) is limited to, already checked against the caller
/// (ORG25-1). <see cref="ResourceAuthorizationService"/> narrows every list with it; background work has none.
/// </summary>
public interface IOrganizationSelection
{
    /// <summary>The chosen organization; null for every organization the caller may read.</summary>
    int? OrganizationId { get; }
}
