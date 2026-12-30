// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;

namespace Aetheus.Back.Components.PackageRegistry;

/// <summary>Gives each validated registry credential its own bucket of the global rate limit. NuGet, npm and Maven send
/// theirs in the registry's own scheme, which only authorization runs, after the limiter: every restore of a host used to
/// share the bucket of its address. Only a credential the scheme accepted gets a bucket (a token id or a run id, never the
/// token), so a caller cannot obtain fresh allowances by rotating made-up values: those stay on their address. The result
/// is kept by the scheme's handler for the request, so authorization does not validate the credential again.</summary>
internal sealed class PackageRegistryRateLimitPartitionMiddleware(RequestDelegate next)
{
    /// <summary>The bucket of a validated credential the default scheme does not read (an id, never the credential), set
    /// before the limiter runs.</summary>
    internal const string CredentialPartitionItem = "Aetheus.RateLimit.CredentialPartition";

    public async Task InvokeAsync(HttpContext context)
    {
        if (UsesTheRegistryScheme(context.GetEndpoint()))
        {
            var result = await context.AuthenticateAsync(PackageRegistryAuthenticationHandler.SchemeName);
            if (result.Principal is { } principal && Partition(principal) is { } partition)
                context.Items[CredentialPartitionItem] = partition;
        }

        await next(context);
    }

    private static string? Partition(System.Security.Claims.ClaimsPrincipal principal) =>
        principal.FindFirst(PackageRunTokens.RunClaim)?.Value is { } run ? $"run:{run}"
        : principal.FindFirst(PatConstants.TokenIdClaimType)?.Value is { } token ? $"pat:{token}"
        : null;

    private static bool UsesTheRegistryScheme(Endpoint? endpoint) =>
        endpoint?.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(data => string.Equals(
            data.AuthenticationSchemes, PackageRegistryAuthenticationHandler.SchemeName, StringComparison.Ordinal)) == true;
}
