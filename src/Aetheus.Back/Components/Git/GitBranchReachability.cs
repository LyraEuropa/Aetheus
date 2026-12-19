// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Configuration;
using Microsoft.Extensions.Options;

namespace Aetheus.Back.Components.Git;

/// <summary>
/// Answers whether a commit is reachable from a branch tip of an Aetheus-hosted repository, read on
/// disk with git itself. A run records the branch it was asked for, but a caller may pin any commit on
/// it, so the branch name alone proves nothing: only ancestry of the branch tip does (ADR-062).
/// </summary>
internal sealed class GitBranchReachability(
    GitProcessRunner git,
    IOptions<GitLightOptions> options) : IBranchReachability
{
    private readonly GitLightOptions _options = options.Value;

    public async Task<bool> IsReachableFromBranchAsync(
        int projectId, string repositorySlug, string branch, string commit, CancellationToken ct)
    {
        if (!GitBranchNameValidator.IsValid(branch) || !IsCommitId(commit)) return false;
        var diskPath = GitRepoPathResolver.TryResolve(_options.RepositoriesPath, projectId, repositorySlug);
        if (diskPath is null) return false;

        var (tipCode, _, _) = await git.RunGitAsync(
            diskPath, ["rev-parse", "--verify", "--quiet", $"refs/heads/{branch}"], ct, ignoreExitCode: true)
            .ConfigureAwait(false);
        if (tipCode != 0) return false;

        var (ancestorCode, _, _) = await git.RunGitAsync(
            diskPath, ["merge-base", "--is-ancestor", commit, $"refs/heads/{branch}"], ct, ignoreExitCode: true)
            .ConfigureAwait(false);
        return ancestorCode == 0;
    }

    // SHA-1 (40) and SHA-256 (64) object ids, the two hash lengths git repositories use.
    private static bool IsCommitId(string value) =>
        value is { Length: 40 or 64 } && value.All(Uri.IsHexDigit);
}
