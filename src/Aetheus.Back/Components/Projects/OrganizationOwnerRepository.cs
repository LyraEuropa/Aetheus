// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Shared.Components.Organizations;

namespace Aetheus.Back.Components.Projects;

public sealed class OrganizationOwnerRepository(AppDbContext db, IPermissionRepository permissions) : IOrganizationOwnerRepository
{
    public async Task<OwnedResource?> FindResourceAsync(OrganizationOwnedKind kind, long id, CancellationToken ct)
    {
        // Alert occurrences alone are numbered past an int.
        if (kind == OrganizationOwnedKind.Alert)
            return Of(ResourceType.Server, await db.AlertOccurrences.AsNoTracking()
                .Where(alert => alert.Id == id).Select(alert => alert.ServerId).FirstOrDefaultAsync(ct).ConfigureAwait(false));
        return id is > 0 and <= int.MaxValue ? await FindAsync(kind, (int)id, ct).ConfigureAwait(false) : null;
    }

    private async Task<OwnedResource?> FindAsync(OrganizationOwnedKind kind, int id, CancellationToken ct) =>
        OwnRightsType(kind) is { } type ? new OwnedResource(type, id) : await FindHolderAsync(kind, id, ct).ConfigureAwait(false);

    /// <summary>The kinds that carry their own rights: the object asked about is the resource itself.</summary>
    private static ResourceType? OwnRightsType(OrganizationOwnedKind kind) => kind switch
    {
        OrganizationOwnedKind.Project => ResourceType.Project,
        OrganizationOwnedKind.Server => ResourceType.Server,
        OrganizationOwnedKind.Pipeline => ResourceType.Pipeline,
        OrganizationOwnedKind.PipelineTemplate => ResourceType.PipelineTemplate,
        OrganizationOwnedKind.Environment => ResourceType.Environment,
        OrganizationOwnedKind.Release => ResourceType.Release,
        OrganizationOwnedKind.Vault => ResourceType.Vault,
        OrganizationOwnedKind.VariableLibrary => ResourceType.VariableLibrary,
        _ => null
    };

    /// <summary>The other kinds have the rights of the project, pipeline or server their row names.</summary>
    private async Task<OwnedResource?> FindHolderAsync(OrganizationOwnedKind kind, int id, CancellationToken ct) => kind switch
    {
        OrganizationOwnedKind.PipelineRun => Of(ResourceType.Pipeline, await db.PipelineRuns.AsNoTracking()
            .Where(run => run.Id == id).Select(run => (int?)run.PipelineId).FirstOrDefaultAsync(ct).ConfigureAwait(false)),
        OrganizationOwnedKind.GitRepository => Of(ResourceType.Project, await db.GitConnections.AsNoTracking()
            .Where(connection => connection.Id == id).Select(connection => (int?)connection.ProjectId).FirstOrDefaultAsync(ct).ConfigureAwait(false)),
        OrganizationOwnedKind.GitCommit => Of(ResourceType.Project, await db.GitCommits.AsNoTracking()
            .Where(commit => commit.Id == id).Select(commit => (int?)commit.ProjectId).FirstOrDefaultAsync(ct).ConfigureAwait(false)),
        OrganizationOwnedKind.GitBranch => Of(ResourceType.Project, await db.GitBranches.AsNoTracking()
            .Where(branch => branch.Id == id).Select(branch => (int?)branch.ProjectId).FirstOrDefaultAsync(ct).ConfigureAwait(false)),
        OrganizationOwnedKind.AnalysisFinding => Of(ResourceType.Project, await db.AnalysisFindings.AsNoTracking()
            .Where(finding => finding.Id == id).Select(finding => (int?)finding.ProjectId).FirstOrDefaultAsync(ct).ConfigureAwait(false)),
        OrganizationOwnedKind.Artifact => Of(ResourceType.Pipeline, await db.PipelineArtifacts.AsNoTracking()
            .Where(artifact => artifact.Id == id).Select(artifact => (int?)artifact.PipelineId).FirstOrDefaultAsync(ct).ConfigureAwait(false)),
        OrganizationOwnedKind.AiTask => await FindAiTaskOwnerAsync(id, ct).ConfigureAwait(false),
        _ => null
    };

    public async Task<OrganizationOwnerDto?> FindOwnerAsync(OwnedResource resource, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (await permissions.GetResourceOrganizationIdAsync(resource.Type, resource.Id, ct).ConfigureAwait(false) is not { } organizationId)
            return null;
        return await db.Organizations.AsNoTracking()
            .Where(organization => organization.Id == organizationId)
            .Select(organization => new OrganizationOwnerDto(organization.Id, organization.Name))
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    /// <summary>An AI task is defined on a project or on a server.</summary>
    private async Task<OwnedResource?> FindAiTaskOwnerAsync(int id, CancellationToken ct)
    {
        var task = await db.AiTaskDefinitions.AsNoTracking()
            .Where(definition => definition.Id == id)
            .Select(definition => new { definition.ProjectId, definition.ServerId })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return task is null ? null : Of(ResourceType.Project, task.ProjectId) ?? Of(ResourceType.Server, task.ServerId);
    }

    private static OwnedResource? Of(ResourceType type, int? id) => id is { } known ? new OwnedResource(type, known) : null;
}
