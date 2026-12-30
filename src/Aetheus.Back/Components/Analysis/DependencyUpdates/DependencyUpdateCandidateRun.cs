// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Pipelines;

namespace Aetheus.Back.Components.Analysis.DependencyUpdates;

/// <summary>Who may merge an update and launch the candidate after it: the project's candidate pipeline and its owner, or why nobody may.</summary>
internal sealed record DependencyUpdateCandidateReadiness(int? PipelineId, string? PipelineName, string? Owner, string? Refusal)
{
    public static DependencyUpdateCandidateReadiness Refused(string reason) => new(null, null, null, reason);
}

/// <summary>Decision of 2026-12-09: the candidate side of an update's merge.</summary>
internal interface IDependencyUpdateCandidateRun
{
    /// <summary>Checked before anything is merged, so an update is never merged without someone allowed to merge it and to launch the
    /// candidate after it.</summary>
    Task<DependencyUpdateCandidateReadiness> CheckAsync(int projectId, int repositoryId, string integrationBranch, CancellationToken ct);

    /// <summary>Launches the candidate on the integration branch at the merge commit, for its owner. One run per update and commit: a
    /// second call (a retry, a sweep racing the event) returns the run the first one made.</summary>
    Task<DependencyUpdateLaunch> LaunchAsync(DependencyUpdateCandidateReadiness readiness, string branch, string commit, int updateId, CancellationToken ct);
}

/// <summary>
/// Decision of 2026-12-09: a patch or minor update whose CI and QA succeeded is merged and followed by the project's candidate (template
/// <c>application-candidate</c>, else a pipeline named <c>&lt;prefix&gt;-candidate</c>), under the identity of that pipeline's OWNER and
/// no other, as the lock refresh is (R-6): the owner must exist, be active, hold Write on the project (what merging a pull request
/// asks of a person), <c>pipeline.run</c> on the candidate and Admin on every server it targets (F-EXEC-1b). The merge and the launch are
/// audited in a scope acting for the owner. The candidate keeps its own gates: its quality and security grades, and the approval of
/// a deployment to production, which nothing here approves.
/// </summary>
internal sealed class DependencyUpdateCandidateRun(
    DependencyUpdateRepository repository,
    IResourceAuthorizationService authz,
    IPipelineRunService runs,
    IServiceScopeFactory scopes) : IDependencyUpdateCandidateRun
{
    public const string TriggerSource = "DependencyUpdateCandidate";

    public async Task<DependencyUpdateCandidateReadiness> CheckAsync(int projectId, int repositoryId, string integrationBranch, CancellationToken ct)
    {
        var pipelines = await repository.GetPipelinesAsync(projectId, repositoryId, ct).ConfigureAwait(false);
        if (DependencyUpdateRoles.Candidate(pipelines) is not { } candidate)
            return DependencyUpdateCandidateReadiness.Refused(
                "The project has no candidate pipeline (template application-candidate, named <prefix>-candidate or <prefix>-validation): an update is merged only to be followed by a candidate.");
        var owner = (await repository.FindOwnedPipelineAsync(candidate.Id, ct).ConfigureAwait(false))?.Owner;
        if (await OwnerRefusalAsync(projectId, candidate, owner, ct).ConfigureAwait(false) is { } refusal)
            return DependencyUpdateCandidateReadiness.Refused(refusal);

        PipelineRunPreparation? preparation;
        try
        {
            preparation = await runs.PrepareRunAsync(candidate.Id, integrationBranch, ct).ConfigureAwait(false);
        }
        catch (BadRequestException problem)
        {
            // Mandatory catch: a definition that cannot be prepared is a reason not to merge yet, said on the update.
            return DependencyUpdateCandidateReadiness.Refused($"The candidate pipeline '{candidate.Name}' cannot be prepared on {integrationBranch}: {problem.Message}");
        }

        if (preparation is null)
            return DependencyUpdateCandidateReadiness.Refused($"The candidate pipeline '{candidate.Name}' cannot be prepared on {integrationBranch}.");
        return await DependencyUpdateLockRefresh.AdministersAsync(authz, owner!, preparation.TargetServerIds, ct).ConfigureAwait(false)
            ? new DependencyUpdateCandidateReadiness(candidate.Id, candidate.Name, owner, null)
            : DependencyUpdateCandidateReadiness.Refused($"The owner '{owner}' of the candidate pipeline '{candidate.Name}' is not Admin of every server it targets.");
    }

    /// <summary>The owner's own standing, read from the accounts: an account deleted or disabled is said as such.</summary>
    private async Task<string?> OwnerRefusalAsync(int projectId, DependencyUpdatePipeline candidate, string? owner, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(owner))
            return $"The candidate pipeline '{candidate.Name}' has no owner, and an update is merged only under that owner's rights: re-save it as an authorized user.";
        switch (await repository.IsUserActiveAsync(owner, ct).ConfigureAwait(false))
        {
            case null:
                return $"The owner '{owner}' of the candidate pipeline '{candidate.Name}' no longer exists, and an update is merged under no other identity.";
            case false:
                return $"The owner '{owner}' of the candidate pipeline '{candidate.Name}' is disabled, and an update is merged under no other identity.";
        }

        if (!await authz.HasPermissionAsync(owner, ResourceType.Project, projectId, Permission.Write, ct).ConfigureAwait(false))
            return $"The owner '{owner}' of the candidate pipeline '{candidate.Name}' may not write the project's repository, so may not merge into it.";
        return await authz.HasPermissionAsync(owner, PermissionKeys.PipelineRun, candidate.Id, ct).ConfigureAwait(false)
            ? null
            : $"The owner '{owner}' of the candidate pipeline '{candidate.Name}' may not run it (permission {PermissionKeys.PipelineRun}).";
    }

    public async Task<DependencyUpdateLaunch> LaunchAsync(
        DependencyUpdateCandidateReadiness readiness, string branch, string commit, int updateId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(readiness);
        if (readiness is not { PipelineId: { } pipelineId, Owner: { } owner })
            return new DependencyUpdateLaunch(null, readiness.Refusal ?? "No candidate pipeline was checked for this update.");
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IAuditActor>().ActAs(owner);
        var scopedRuns = scope.ServiceProvider.GetRequiredService<IPipelineRunService>();
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [PipelineRunService.SourceBranchVariable] = branch,
            [PipelineRunService.SourceCommitVariable] = commit,
            [DependencyUpdatePipelines.UpdateVariable] = updateId.ToString(CultureInfo.InvariantCulture)
        };
        try
        {
            // The automated path authorizes the pipeline's owner on the servers of the branch's definition, and records a refusal as a run.
            var preparation = await scopedRuns.PrepareAutomatedRunAsync(pipelineId, TriggerSource, variables, ct).ConfigureAwait(false);
            if (preparation is null)
                return new DependencyUpdateLaunch(null, "The run was not authorized for the pipeline's owner; its runs list says why.");
            if (!string.Equals(preparation.Pipeline.CreatedByUsername, owner, StringComparison.Ordinal))
            {
                const string changed = "The owner of the candidate pipeline changed since it was checked.";
                await scopedRuns.RecordRefusedAutomatedLaunchAsync(pipelineId, TriggerSource, changed, variables, ct).ConfigureAwait(false);
                return new DependencyUpdateLaunch(null, changed);
            }

            var run = await scopedRuns.TriggerPreparedRunAsync(preparation with { InitiatedBy = owner }, variables, null, ct,
                idempotencyKey: IdempotencyKey(updateId, commit)).ConfigureAwait(false);
            return run is null ? new DependencyUpdateLaunch(null, "The candidate pipeline returned no run.") : new DependencyUpdateLaunch(run.Id, null);
        }
        catch (BadRequestException refusal)
        {
            // Mandatory catch: an automated preparation or launch refuses by throwing, after recording a failed run that carries the
            // reason. The update says why its candidate did not start, and tries again at the next pass.
            return new DependencyUpdateLaunch(null, refusal.Message);
        }
    }

    /// <summary>One candidate per update and merge commit (the short commit keeps the key well under its bound).</summary>
    internal static string IdempotencyKey(int updateId, string commit) =>
        $"dependency-update-candidate-{updateId.ToString(CultureInfo.InvariantCulture)}-{(commit.Length > 12 ? commit[..12] : commit)}";
}
