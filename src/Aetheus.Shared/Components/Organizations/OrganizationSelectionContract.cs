// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Organizations;

/// <summary>
/// How a client says which organization the whole site is limited to (ORG25-1): the front sends the choice of the
/// account menu with every request and every realtime connection, and the server narrows every list to it. No value
/// means every organization the caller may read. It is a request, never a right: an organization the caller does not
/// belong to is refused (<see cref="OrganizationErrorCodes.SelectionRefused"/>).
/// </summary>
public static class OrganizationSelectionContract
{
    /// <summary>The request header holding the id of the chosen organization.</summary>
    public const string HeaderName = "X-Aetheus-Organization";

    /// <summary>The same choice on a realtime connection: a browser cannot add a header to a WebSocket.</summary>
    public const string HubQueryName = "organization";
}
