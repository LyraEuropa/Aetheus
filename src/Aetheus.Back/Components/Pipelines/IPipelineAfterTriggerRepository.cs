// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>A pipeline that belongs to a project, with what an <c>after:</c> reference names it by: its own name and its
/// project's (unique) name, and the organization that bounds every resolution.</summary>
public sealed record PipelineAfterIdentity(int PipelineId, string PipelineName, int ProjectId, string ProjectName, int OrganizationId);

/// <summary>A pipeline that declares <c>trigger: after</c>, read for the engine: its stored definition and its project's
/// name (null for a pipeline of no project, which an <c>after:</c> without <c>project:</c> cannot resolve).</summary>
public sealed record PipelineAfterFollower(int PipelineId, string PipelineName, string? ProjectName, string YamlDefinition);

/// <summary>
/// Recette R-40: the queries of the <c>after:</c> trigger. Every lookup is bounded by an organization: a pipeline of
/// another organization is never returned, so a reference to it reads exactly as a reference to nothing.
/// </summary>
public interface IPipelineAfterTriggerRepository
{
    /// <summary>The run's pipeline, when it belongs directly to a project; null otherwise or for an unknown run.</summary>
    Task<PipelineAfterIdentity?> GetRunPipelineAsync(int runId, CancellationToken ct = default);

    /// <summary>The pipelines of <paramref name="organizationId"/> that declare <c>trigger: after</c>, imported ones
    /// excepted (an imported pipeline never fires on its own, R-11).</summary>
    Task<List<PipelineAfterFollower>> GetFollowersAsync(int organizationId, CancellationToken ct = default);

    /// <summary>The pipeline named <paramref name="pipelineName"/> of the project named <paramref name="projectName"/>,
    /// when that project belongs to <paramref name="organizationId"/>; null otherwise, whether it does not exist or
    /// belongs to another organization.</summary>
    Task<PipelineAfterIdentity?> FindInOrganizationAsync(
        int organizationId, string projectName, string pipelineName, CancellationToken ct = default);

    /// <summary>The pipeline <paramref name="pipelineId"/> when it belongs directly to a project of
    /// <paramref name="organizationId"/>; null otherwise.</summary>
    Task<PipelineAfterIdentity?> GetInOrganizationAsync(int organizationId, int pipelineId, CancellationToken ct = default);

    /// <summary>The name of project <paramref name="projectId"/>; null when it does not exist.</summary>
    Task<string?> GetProjectNameAsync(int projectId, CancellationToken ct = default);
}
