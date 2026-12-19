// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Http;

namespace Aetheus.Back.Components.Pipelines;

internal sealed class PipelineOwnershipResolver(
    IPipelineProjectOwnerReader repository,
    IHttpContextAccessor httpContextAccessor,
    ILogger logger)
{
    internal string? CurrentUsername =>
        httpContextAccessor.HttpContext?.User?.Identity?.Name;

    /// <summary>The owner of a pipeline created by a git sync: the authenticated pusher the push event carries
    /// when that name is a real, active user (a push is synchronised off the request, so the HTTP context has
    /// no user), else the usual resolution (the current user, then the project's organization owner). Never
    /// the "system" sentinel and never an arbitrary user.</summary>
    internal async Task<string?> ResolveForSyncAsync(int projectId, string? pusherUsername, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(pusherUsername)
            && !await IsUnresolvableAsync(pusherUsername, ct).ConfigureAwait(false))
        {
            return pusherUsername;
        }

        return await ResolveAsync(projectId, ct).ConfigureAwait(false);
    }

    internal async Task<string?> ResolveAsync(int projectId, CancellationToken ct)
    {
        var owner = CurrentUsername;
        if (string.IsNullOrEmpty(owner))
            owner = await repository.GetProjectOwnerUsernameAsync(projectId, ct).ConfigureAwait(false);
        return owner;
    }

    internal async Task<bool> IsUnresolvableAsync(string? owner, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(owner)
            || string.Equals(owner, "system", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !await repository.IsActiveUsernameAsync(owner, ct).ConfigureAwait(false);
    }

    internal ConflictException MissingOwner(int projectId, string pipelineName)
    {
        logger.LogError(
            "Cannot synchronize pipeline '{PipelineName}' for project {ProjectId}: no authenticated pusher or active organization owner could be resolved",
            pipelineName,
            projectId);
        return new ConflictException(
            $"Pipeline '{pipelineName}' cannot be synchronized because project {projectId} has no authenticated pusher or organization owner. Assign an organization Owner and retry.");
    }
}
