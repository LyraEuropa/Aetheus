// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Git;

/// <summary>Whether a commit is reachable from a branch tip of an internal repository.</summary>
public interface IBranchReachability
{
    Task<bool> IsReachableFromBranchAsync(
        int projectId, string repositorySlug, string branch, string commit, CancellationToken ct);
}
