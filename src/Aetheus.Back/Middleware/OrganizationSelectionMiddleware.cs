// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Back.Components.Shared;
using Aetheus.Shared.Components.Organizations;

namespace Aetheus.Back.Middleware;

/// <summary>
/// Reads the organization the site is limited to (<see cref="OrganizationSelectionContract.HeaderName"/>, ORG25-1),
/// refuses one the caller may not choose (403, <see cref="OrganizationErrorCodes.SelectionRefused"/>) and hands it to the
/// request's <see cref="OrganizationSelection"/>. The choice only narrows what the caller's rights already give. An
/// endpoint marked <see cref="NotOrganizationScopedAttribute"/>, a request without the header and an anonymous one pass
/// unchanged.
/// </summary>
public sealed class OrganizationSelectionMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(
        HttpContext context, OrganizationSelection selection, IResourceAuthorizationService authorization)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(authorization);
        var requested = context.Request.Headers[OrganizationSelectionContract.HeaderName];
        if (requested.Count == 0
            || context.User.Identity?.IsAuthenticated != true
            || context.GetEndpoint()?.Metadata.GetMetadata<NotOrganizationScopedAttribute>() is not null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        if (!int.TryParse(requested.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var organizationId)
            || !await authorization.CanSelectOrganizationAsync(context.User, organizationId, context.RequestAborted).ConfigureAwait(false))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new ApiError
            {
                Message = "This organization is not one you may choose.",
                Code = OrganizationErrorCodes.SelectionRefused
            }, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        selection.Choose(organizationId);
        await next(context).ConfigureAwait(false);
    }
}
