// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Services;

/// <summary>
/// The scoped holder of the request's choice, written once by <see cref="Aetheus.Back.Middleware.OrganizationSelectionMiddleware"/>
/// (HTTP) or <see cref="Aetheus.Back.Hubs.OrganizationSelectionHubFilter"/> (realtime) and read by the authorization service.
/// </summary>
public sealed class OrganizationSelection : IOrganizationSelection
{
    public int? OrganizationId { get; private set; }

    public void Choose(int organizationId) => OrganizationId = organizationId;
}
