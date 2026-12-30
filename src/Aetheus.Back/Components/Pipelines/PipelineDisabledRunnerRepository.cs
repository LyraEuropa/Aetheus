// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>A server a stage's selector would have picked as pipeline runner, but whose runner gate is off.</summary>
/// <param name="AutoDisabled">True when the agent's own heartbeat turned it off (it reported it cannot run
/// pipelines); false when an administrator did.</param>
public sealed record DisabledRunnerCandidate(int ServerId, string Name, bool AutoDisabled);

/// <summary>
/// Explains an empty runner candidate set: the servers the same selector, organization and OS rules as
/// <see cref="IPipelineRunnerTargetReader.FindCandidateTargetServerIdsAsync"/> (non-deploy stage) would accept, were their
/// <see cref="Server.PipelineRunnerEnabled"/> gate on. Read-only; it never makes a server a candidate.
/// </summary>
internal sealed class PipelineDisabledRunnerRepository(AppDbContext db)
{
    public async Task<DisabledRunnerCandidate[]> FindAsync(
        string? pool, string? environment, string? agent, OsType requiredOs, int? organizationId, int? projectId,
        CancellationToken ct)
    {
        IQueryable<Server> query;
        if (!string.IsNullOrEmpty(pool))
            query = db.AgentPoolServers
                .Where(item => item.AgentPool.Name == pool
                    && (organizationId == null || item.AgentPool.OrganizationId == organizationId.Value))
                .Select(item => item.Server);
        else if (!string.IsNullOrEmpty(environment))
            query = PipelineEnvironmentMembers.Of(db, environment, projectId);
        else
            query = db.Servers;
        // Same agent selector as FindAgentCandidateIdsAsync: the server's name, or one of its tags. Without any explicit
        // selector the organization-wide fallback applies, which the unfiltered query is.
        var agentSelector = string.IsNullOrEmpty(pool) && string.IsNullOrEmpty(environment)
            && !string.IsNullOrEmpty(agent) && !agent.Equals("default", StringComparison.OrdinalIgnoreCase)
                ? agent
                : null;

        query = query.Where(server => !server.PipelineRunnerEnabled);
        if (organizationId is { } orgId)
            query = query.Where(server => server.OrganizationId == orgId);
        if (requiredOs != OsType.Unknown)
            query = query.Where(server => server.OsType == requiredOs);

        var rows = await query
            .Select(server => new { server.Id, server.Name, server.Tags, server.PipelineRunnerAutoDisabled })
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        return rows
            .Where(row => agentSelector is null
                || row.Name == agentSelector
                || TagsHelper.DeserializeTags(row.Tags).Contains(agentSelector, StringComparer.OrdinalIgnoreCase))
            .OrderBy(row => row.Name, StringComparer.Ordinal)
            .Select(row => new DisabledRunnerCandidate(row.Id, row.Name, row.PipelineRunnerAutoDisabled))
            .ToArray();
    }
}
