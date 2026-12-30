// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Shared.Components.Organizations;

namespace Aetheus.Back.Components.Projects;

public sealed class OrganizationOwnerService(
    IOrganizationOwnerRepository owners, IResourceAuthorizationService authz, IPipelineTemplateService templates) : IOrganizationOwnerService
{
    public async Task<OrganizationOwnerDto?> FindOwnerAsync(ClaimsPrincipal user, OrganizationOwnedKind kind, long id, CancellationToken ct)
    {
        if (await owners.FindResourceAsync(kind, id, ct).ConfigureAwait(false) is not { } resource
            || !await authz.HasPermissionAsync(user, resource.Type, resource.Id, Permission.Read, ct).ConfigureAwait(false))
            return null;
        // A shared delivery template is offered to every organization: it is nobody else's.
        if (kind == OrganizationOwnedKind.PipelineTemplate && await templates.IsSharedCatalogTemplateAsync(resource.Id, ct).ConfigureAwait(false))
            return null;
        return await owners.FindOwnerAsync(resource, ct).ConfigureAwait(false);
    }
}
