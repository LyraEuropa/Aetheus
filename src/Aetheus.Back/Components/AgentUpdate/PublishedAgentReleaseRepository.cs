// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.AgentUpdate;

/// <summary>
/// Reads the agent release artifacts the independent agent pipeline published. The owner rule is the
/// one the package registry applies to a run's publication (<c>PackageRunTokens</c>): an agent release
/// reaches every server of the fleet, so only a pipeline owned by an active site administrator, the
/// authority that may already change anything on this instance, can publish one.
///
/// The owner alone is not enough: anybody holding <c>pipeline.run</c> on that pipeline may start it, on
/// any branch, with any pinned commit. So the run must also have been started by an active site
/// administrator (the launcher's "Triggered" audit entry, the only record of who pressed the button),
/// on a protected branch of the pipeline's own internal repository. Whether the commit is really on that
/// branch is a git question, answered by the store (the Git module's <c>PublishedAgentReleaseStore</c>).
/// </summary>
internal sealed class PublishedAgentReleaseRepository(AppDbContext db) : IPublishedAgentReleaseRepository
{
    public async Task<IReadOnlyList<PublishedAgentReleaseArtifact>> GetPublishedAsync(
        IReadOnlyCollection<string> pipelineNames, string artifactName, IReadOnlyCollection<string> protectedBranches, int take,
        CancellationToken ct)
    {
        var branches = protectedBranches.ToList();
        var pipelines = pipelineNames.ToList();
        var siteAdmins = db.Users
            .Where(user => user.IsActive
                           && user.UserRoles.Any(userRole =>
                               userRole.Role.Name == RoleNames.Admin && userRole.Role.OrganizationId == null))
            .Select(user => user.Username);
        return await db.PipelineArtifacts
            .AsNoTracking()
            .Where(artifact => artifact.Name == artifactName
                               && pipelines.Contains(artifact.Pipeline.Name)
                               && artifact.Sha256 != null
                               && artifact.PipelineRun.Status == PipelineStatus.Success
                               && !artifact.PipelineRun.ResultRefused
                               && artifact.PipelineRun.CommitHash != null
                               && artifact.PipelineRun.BranchName != null
                               && branches.Contains(artifact.PipelineRun.BranchName)
                               && artifact.Pipeline.SourceRepository != null
                               && artifact.Pipeline.CreatedByUsername != null
                               && siteAdmins.Contains(artifact.Pipeline.CreatedByUsername)
                               && db.AuditLogs.Any(entry => entry.Action == TriggeredAction
                                                            && entry.EntityType == RunEntityType
                                                            && entry.EntityId == artifact.PipelineRunId
                                                            && siteAdmins.Contains(entry.Username)))
            .OrderByDescending(artifact => artifact.CreatedAt)
            .ThenByDescending(artifact => artifact.Id)
            .Take(take)
            .Select(artifact => new PublishedAgentReleaseArtifact(
                artifact.Id,
                artifact.PipelineRun.CommitHash!,
                artifact.CreatedAt,
                artifact.PipelineRun.BranchName!,
                artifact.Pipeline.SourceRepository!.ProjectId,
                artifact.Pipeline.SourceRepository.Slug,
                artifact.Sha256!,
                artifact.SizeBytes))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    // What PipelineRunLauncher audits when it starts a run, under the caller's name.
    private const string TriggeredAction = "Triggered";
    private const string RunEntityType = "PipelineRun";
}
