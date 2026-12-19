// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Git;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Analysis.DependencyUpdates;

/// <summary>Where an update's branch stands against the branch it is merged into: <c>develop</c> when the repository has one (the
/// integration branch the deployments' default branch follows), else the repository's default branch. A head is null when its branch
/// does not exist; <see cref="IntegrationIncluded"/> says whether the integration head is already in the update's branch.</summary>
internal sealed record DependencyUpdateBranches(string IntegrationBranch, string? BranchHead, string? IntegrationHead, bool IntegrationIncluded);

/// <summary>What a git step of the merge gave: the commit the branch now points at, or why it was not done.</summary>
internal sealed record DependencyUpdateGitStep(string? CommitSha, string? Error);

/// <summary>Decision of 2026-12-09: the git side of merging an update, on an internal repository, through the platform's git service only.</summary>
internal interface IDependencyUpdateMerging
{
    Task<DependencyUpdateBranches> ReadBranchesAsync(GitInternalRepo repository, string branch, CancellationToken ct);

    /// <summary>Merges the integration branch into the update's branch, so what is merged afterwards is exactly what the CI and the QA
    /// tested. A direct ref write, not a push: it triggers no pipeline.</summary>
    Task<DependencyUpdateGitStep> TakeIntegrationBranchAsync(GitInternalRepo repository, string branch, string integrationBranch, CancellationToken ct);

    Task<DependencyUpdatePullRequest?> GetPullRequestAsync(int pullRequestId, CancellationToken ct);

    /// <summary>Merges the update's pull request into its target, in a scope acting for <paramref name="owner"/> (the audit names them).
    /// The merge commit, or why it was not made.</summary>
    Task<DependencyUpdateGitStep> MergeAsync(GitInternalRepo repository, int pullRequestNumber, string owner, CancellationToken ct);
}

internal sealed class DependencyUpdateMerging(
    DependencyUpdateRepository repository,
    IGitLightService light,
    IGitLightCliService cli,
    IBranchReachability reachability,
    IServiceScopeFactory scopes) : IDependencyUpdateMerging
{
    public async Task<DependencyUpdateBranches> ReadBranchesAsync(GitInternalRepo repository, string branch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var diskPath = light.ResolveDiskPath(repository.ProjectId, repository.Slug);
        var names = (await cli.GetBranchesAsync(diskPath, repository.DefaultBranch, ct).ConfigureAwait(false)).Select(one => one.Name).ToHashSet(StringComparer.Ordinal);
        var integration = names.Contains(GitDevelopBranchProvisioner.BranchName) ? GitDevelopBranchProvisioner.BranchName : repository.DefaultBranch;
        var head = names.Contains(branch) ? await HeadAsync(diskPath, branch, ct).ConfigureAwait(false) : null;
        var integrationHead = names.Contains(integration) ? await HeadAsync(diskPath, integration, ct).ConfigureAwait(false) : null;
        var included = head is not null && integrationHead is not null
                       && (string.Equals(head, integrationHead, StringComparison.Ordinal)
                           || await reachability.IsReachableFromBranchAsync(repository.ProjectId, repository.Slug, branch, integrationHead, ct).ConfigureAwait(false));
        return new DependencyUpdateBranches(integration, head, integrationHead, included);
    }

    public async Task<DependencyUpdateGitStep> TakeIntegrationBranchAsync(
        GitInternalRepo repository, string branch, string integrationBranch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repository);
        // Only an update's own branch is ever written here, never the integration or the default branch.
        if (!DependencyUpdateBranch.IsOurs(branch)) return new DependencyUpdateGitStep(null, $"'{branch}' is not a branch an update may write.");
        var diskPath = light.ResolveDiskPath(repository.ProjectId, repository.Slug);
        var (merged, commit, error) = await cli.MergeBranchesAsync(
            diskPath, integrationBranch, branch, DependencyUpdateGit.Author, $"{DependencyUpdateGit.Author}@aetheus", ct).ConfigureAwait(false);
        return merged && !string.IsNullOrWhiteSpace(commit)
            ? new DependencyUpdateGitStep(commit, null)
            : new DependencyUpdateGitStep(null, error ?? "git gave no commit.");
    }

    public Task<DependencyUpdatePullRequest?> GetPullRequestAsync(int pullRequestId, CancellationToken ct) =>
        repository.GetPullRequestAsync(pullRequestId, ct);

    public async Task<DependencyUpdateGitStep> MergeAsync(GitInternalRepo repository, int pullRequestNumber, string owner, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repository);
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IAuditActor>().ActAs(owner);
        var git = scope.ServiceProvider.GetRequiredService<IGitLightService>();
        try
        {
            var merged = await git.MergePullRequestAsync(repository.Id, pullRequestNumber, DependencyUpdateGit.Author, ct).ConfigureAwait(false);
            return merged is { MergeCommitSha: { Length: > 0 } commit }
                ? new DependencyUpdateGitStep(commit, null)
                : new DependencyUpdateGitStep(null, $"The pull request #{pullRequestNumber} is no longer open.");
        }
        catch (InvalidOperationException refusal)
        {
            // Mandatory catch: the git service reports a merge it could not make (a conflict, a failed git command) by throwing. The
            // update keeps its branch and its pull request and says why, instead of failing the pass.
            return new DependencyUpdateGitStep(null, refusal.Message);
        }
    }

    private async Task<string?> HeadAsync(string diskPath, string branch, CancellationToken ct)
    {
        var commits = await cli.GetCommitsAsync(diskPath, branch, 0, 1, ct: ct).ConfigureAwait(false);
        return commits.Count == 0 ? null : commits[0].Sha;
    }
}
