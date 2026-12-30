// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Shared.Components.Organizations;
using Microsoft.AspNetCore.SignalR;

namespace Aetheus.Back.Hubs;

/// <summary>
/// The realtime side of the organization the site is limited to (ORG25-1): the connection carries the choice in its
/// address (<see cref="OrganizationSelectionContract.HubQueryName"/>), checked on every call and handed to the call's
/// <see cref="OrganizationSelection"/>, so the groups a client joins are those of the chosen organization. An
/// organization the caller may not choose is refused.
/// </summary>
public sealed class OrganizationSelectionHubFilter : IHubFilter
{
    public async ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext invocationContext, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        ArgumentNullException.ThrowIfNull(invocationContext);
        ArgumentNullException.ThrowIfNull(next);
        var requested = invocationContext.Context.GetHttpContext()?.Request.Query[OrganizationSelectionContract.HubQueryName].ToString();
        if (!string.IsNullOrEmpty(requested))
        {
            var services = invocationContext.ServiceProvider;
            if (invocationContext.Context.User is not { } user
                || !int.TryParse(requested, NumberStyles.None, CultureInfo.InvariantCulture, out var organizationId)
                || !await services.GetRequiredService<IResourceAuthorizationService>()
                    .CanSelectOrganizationAsync(user, organizationId, invocationContext.Context.ConnectionAborted).ConfigureAwait(false))
                throw new HubException("This organization is not one you may choose.");
            services.GetRequiredService<OrganizationSelection>().Choose(organizationId);
        }
        return await next(invocationContext).ConfigureAwait(false);
    }
}
