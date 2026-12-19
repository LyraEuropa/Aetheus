// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.DependencyUpdates;
using Aetheus.Shared.Components.Git;

namespace Aetheus.Back.Components.Analysis.DependencyUpdates;

/// <summary>
/// Decision of 2026-12-09 (it replaces R-30's "the pull request is opened, merging stays human"): what follows an update of an
/// internal repository whose CI and QA both succeeded.
/// <list type="bullet">
/// <item>A patch or minor update is merged into the integration branch (<c>develop</c>, else the default branch) through its pull
/// request, then the project's candidate is launched there at the merge commit (<see cref="IDependencyUpdateCandidateRun"/>). Production
/// keeps the approval of its deployment: nothing here approves one.</item>
/// <item>Before the merge: the update is not a major one (a major one gets its pull request for the user's review and is never merged
/// here), someone may merge it and launch the candidate (the candidate pipeline's owner), and what is merged is what was tested: when
/// the integration branch moved since, it is merged into the update's branch first and the CI and the QA run again (or, when the
/// branch itself moved, they run again on its new head). No quality grade is compared: the CI and the QA of the branch produce none,
/// so there is nothing cheap to compare with the integration branch; the candidate grades the merged result and its gates decide.</item>
/// <item>Any problem (a red run, a conflict, a merge or a candidate that could not start, nobody allowed to merge) is not a failure:
/// the update is marked <see cref="DependencyUpdateStatus.NeedsAttention"/>, its branch kept, and the subscribers are told once what
/// went wrong and what is retried or needed. The sweep of each pass tries again.</item>
/// </list>
/// </summary>
internal sealed class DependencyUpdateAutoMerge(
    DependencyUpdateRepository store,
    IDependencyUpdateMergeRequests mergeRequests,
    IDependencyUpdateMerging merging,
    IDependencyUpdateCandidateRun candidates,
    DependencyUpdateCiLaunch ciLaunch,
    DependencyUpdateNotices notices,
    TimeProvider timeProvider,
    ILogger<DependencyUpdateAutoMerge> logger)
{
    private const int MaxReasonLength = 2048;
    private const string Integration = "the integration branch";

    /// <summary>Starts the notice of a red run and stays in the reason through the retests, so a red run is told once per update.</summary>
    private const string RedRun = "A run of this update did not succeed";

    /// <summary>The CI and the QA of the update both succeeded and its repository is an internal one.</summary>
    public async Task DeliverAsync(DependencyUpdate update, GitInternalRepo repository, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentNullException.ThrowIfNull(repository);
        var branches = await merging.ReadBranchesAsync(repository, update.Branch!, ct).ConfigureAwait(false);
        var pullRequest = update.PullRequestId is { } id ? await merging.GetPullRequestAsync(id, ct).ConfigureAwait(false) : null;
        switch (pullRequest?.Status)
        {
            case PullRequestStatus.Merged:
                // Merged already: by this step before its candidate could start, or by someone. Either way the change is on the
                // integration branch, and what is left is its candidate.
                await LaunchCandidateAsync(update, null, branches.IntegrationBranch, pullRequest.MergeCommitSha, ct).ConfigureAwait(false);
                return;
            case PullRequestStatus.Closed:
                await ClosedByHandAsync(update, pullRequest, ct).ConfigureAwait(false);
                return;
        }

        if (branches.BranchHead is null)
        {
            await AttentionAsync(update, DependencyUpdateAttentionOutcome.BranchGone, $"The branch {update.Branch} no longer exists: nothing was merged.",
                "Nothing is retried for this update.", true, ct).ConfigureAwait(false);
            return;
        }

        pullRequest ??= await OpenAsync(update, repository, branches.IntegrationBranch, ct).ConfigureAwait(false);
        if (pullRequest is null)
        {
            await AttentionAsync(update, DependencyUpdateAttentionOutcome.MergeFailed, $"The pull request of {update.Branch} cannot be read back: nothing was merged.",
                "It is looked up (or opened) again at the next pass.", false, ct).ConfigureAwait(false);
            return;
        }

        if (update.IsMajorUpgrade)
        {
            await OfferForReviewAsync(update, ct).ConfigureAwait(false);
            return;
        }

        var readiness = await candidates.CheckAsync(update.ProjectId, update.GitInternalRepoId, branches.IntegrationBranch, ct).ConfigureAwait(false);
        if (readiness.Refusal is { } refusal)
        {
            await AttentionAsync(update, DependencyUpdateAttentionOutcome.MergeNotAuthorized,
                $"Not merged into {branches.IntegrationBranch}: nobody may merge it and launch the candidate.",
                $"{refusal} The pull request #{pullRequest.Number} stays open (it may be merged by hand); the platform checks again at each pass.",
                false, ct).ConfigureAwait(false);
            return;
        }

        if (!string.Equals(pullRequest.TargetBranch, branches.IntegrationBranch, StringComparison.Ordinal))
        {
            // For example a pull request opened into main before develop existed: merging it would skip the integration branch.
            await AttentionAsync(update, DependencyUpdateAttentionOutcome.MergeFailed,
                $"The pull request #{pullRequest.Number} of {update.Branch} targets {pullRequest.TargetBranch}, not {branches.IntegrationBranch}: nothing was merged.",
                $"The platform merges an update only into {branches.IntegrationBranch}. Merge it by hand once reviewed, or close it; the platform "
                + "checks again at each pass.", false, ct).ConfigureAwait(false);
            return;
        }

        if (!branches.IntegrationIncluded || !string.Equals(branches.BranchHead, update.CommitSha, StringComparison.Ordinal))
        {
            await RetestAsync(update, repository, branches, ct).ConfigureAwait(false);
            return;
        }

        await MergeAsync(update, repository, readiness, branches.IntegrationBranch, pullRequest, ct).ConfigureAwait(false);
    }

    /// <summary>A CI or QA run of the update ended otherwise than in success. Said once per update, not once per run: a run of a retest
    /// (after the integration branch moved) that ends red again marks the update as needing attention without a second notice, until the
    /// update changes state (merged, or another kind of problem). On the sweep (<paramref name="retry"/>), the CI and the QA run again
    /// when the integration branch or the update's branch moved, so at most once per new head.</summary>
    public async Task RunNotGreenAsync(DependencyUpdate update, string run, int runId, PipelineStatus status, bool retry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        var headline = $"{RedRun}: the {run} run #{runId} of {update.Branch} ended as {status}; nothing was merged, the branch is kept.";
        var detail = $"Fix the cause on the branch (push a commit on it) or on {Integration}: the platform runs the CI and the QA again by itself "
                     + "when either moves (it merges the integration branch into the update's branch first), and merges once both succeed.";
        if (!ToldRed(update))
        {
            await AttentionAsync(update, DependencyUpdateAttentionOutcome.RunFailed, headline, detail, false, ct).ConfigureAwait(false);
            return;
        }

        if (!Said(update, headline))
        {
            // Red again after a retest: the same state as already told, recorded without a second notice.
            update.Status = DependencyUpdateStatus.NeedsAttention;
            update.Reason = Keep($"{headline} {detail}", update.Reason);
            update.UpdatedAt = Now();
            await store.SaveAsync(ct).ConfigureAwait(false);
        }

        if (!retry || await mergeRequests.FindRepositoryAsync(update.GitInternalRepoId, update.ProjectId, ct).ConfigureAwait(false) is not { IsMirror: false } row)
            return;
        var branches = await merging.ReadBranchesAsync(row.Repository, update.Branch!, ct).ConfigureAwait(false);
        if (branches.BranchHead is null)
            await AttentionAsync(update, DependencyUpdateAttentionOutcome.BranchGone, $"The branch {update.Branch} no longer exists: nothing was merged.",
                "Nothing is retried for this update.", true, ct).ConfigureAwait(false);
        else if (!branches.IntegrationIncluded || !string.Equals(branches.BranchHead, update.CommitSha, StringComparison.Ordinal))
            await RetestAsync(update, row.Repository, branches, ct).ConfigureAwait(false);
    }

    private async Task<DependencyUpdatePullRequest?> OpenAsync(DependencyUpdate update, GitInternalRepo repository, string target, CancellationToken ct)
    {
        update.PullRequestId = await mergeRequests.OpenAsync(repository, update.Branch!, target, Title(update), Description(update, target), ct)
            .ConfigureAwait(false);
        update.UpdatedAt = Now();
        // Saved at once: a retry finds the id (and the open pull request) instead of opening a second one.
        await store.SaveAsync(ct).ConfigureAwait(false);
        return await merging.GetPullRequestAsync(update.PullRequestId.Value, ct).ConfigureAwait(false);
    }

    /// <summary>R-2: a major update is left to the user's review; the platform never merges it.</summary>
    private async Task OfferForReviewAsync(DependencyUpdate update, CancellationToken ct)
    {
        await notices.ReadyAsync(update, DependencyUpdateReadyOutcome.PullRequestOpened, DependencyUpdateLeftBehind.Of(update.Reason), ct).ConfigureAwait(false);
        Settle(update);
        await store.SaveAsync(ct).ConfigureAwait(false);
        logger.LogInformation("Dependency update {UpdateId}: CI and QA succeeded, major upgrade left for review", update.Id);
    }

    private async Task ClosedByHandAsync(DependencyUpdate update, DependencyUpdatePullRequest pullRequest, CancellationToken ct)
    {
        update.Reason = Keep($"The pull request #{pullRequest.Number} was closed by hand: nothing is merged, the update stops here.", update.Reason);
        Settle(update);
        await store.SaveAsync(ct).ConfigureAwait(false);
        logger.LogInformation("Dependency update {UpdateId}: its pull request was closed by hand", update.Id);
    }

    /// <summary>What is merged must be what was tested: the integration branch is merged into the update's branch when it moved, and the
    /// CI then the QA run again on the branch's head before anything is merged.</summary>
    private async Task RetestAsync(DependencyUpdate update, GitInternalRepo repository, DependencyUpdateBranches branches, CancellationToken ct)
    {
        var branch = update.Branch!;
        var toldRed = ToldRed(update);
        string head;
        string why;
        if (!branches.IntegrationIncluded)
        {
            var step = await merging.TakeIntegrationBranchAsync(repository, branch, branches.IntegrationBranch, ct).ConfigureAwait(false);
            if (step.Error is { } error)
            {
                await AttentionAsync(update, DependencyUpdateAttentionOutcome.IntegrationConflict,
                    $"{branches.IntegrationBranch} moved since {branch} was tested, and it does not merge into the branch.",
                    $"{error} Nothing was merged. Merge {branches.IntegrationBranch} into {branch} by hand and push it: the platform then runs the "
                    + "CI and the QA again; it also tries this merge again at each pass.", false, ct).ConfigureAwait(false);
                return;
            }

            head = step.CommitSha!;
            why = $"{branches.IntegrationBranch} moved since {branch} was tested: it was merged into the branch at {head}";
        }
        else
        {
            head = branches.BranchHead!;
            why = $"{branch} moved since it was tested (now at {head})";
        }

        update.CommitSha = head;
        update.CiPipelineRunId = null;
        update.QaPipelineRunId = null;
        update.Status = DependencyUpdateStatus.BranchPushed;
        await ciLaunch.LaunchAsync(update, ct).ConfigureAwait(false);
        var notes = DependencyUpdateLeftBehind.Without(update.Reason);
        update.Reason = Keep($"{why}; the CI and the QA run again before anything is merged." + (notes is null ? string.Empty : $" {notes}")
                             + (toldRed ? $" {RedRun} before; that was reported already." : string.Empty), update.Reason);
        if (update.CiPipelineRunId is null)
        {
            await AttentionAsync(update, DependencyUpdateAttentionOutcome.RunFailed, $"The CI could not run again on {branch} at {head}: nothing was merged.",
                $"{notes} Nothing is retried automatically for this update.", false, ct).ConfigureAwait(false);
            return;
        }

        await store.SaveAsync(ct).ConfigureAwait(false);
        logger.LogInformation("Dependency update {UpdateId}: {Why}, CI run {RunId} launched again", update.Id, why, update.CiPipelineRunId);
    }

    private async Task MergeAsync(
        DependencyUpdate update, GitInternalRepo repository, DependencyUpdateCandidateReadiness readiness, string integration,
        DependencyUpdatePullRequest pullRequest, CancellationToken ct)
    {
        var merge = await merging.MergeAsync(repository, pullRequest.Number, readiness.Owner!, ct).ConfigureAwait(false);
        if (merge.Error is { } error)
        {
            // A sweep racing the completion event may have merged it a moment ago: then only its candidate is left.
            if (await merging.GetPullRequestAsync(pullRequest.Id, ct).ConfigureAwait(false) is { Status: PullRequestStatus.Merged } merged)
            {
                await LaunchCandidateAsync(update, readiness, integration, merged.MergeCommitSha, ct).ConfigureAwait(false);
                return;
            }

            await AttentionAsync(update, DependencyUpdateAttentionOutcome.MergeFailed, $"The merge of {update.Branch} into {integration} failed.",
                $"{error} The pull request #{pullRequest.Number} and the branch are kept; the merge is tried again at each pass.", false, ct)
                .ConfigureAwait(false);
            return;
        }

        var tested = string.Equals(merge.CommitSha, update.CommitSha, StringComparison.Ordinal);
        update.Status = DependencyUpdateStatus.Merged;
        update.Reason = Keep($"Merged into {integration} at {merge.CommitSha} (pull request #{pullRequest.Number}) for '{readiness.Owner}'."
                             + (tested ? string.Empty : $" {integration} moved during the merge: the merge commit itself was not tested on the branch, the candidate tests it."),
            update.Reason);
        update.UpdatedAt = Now();
        // Saved before the candidate: a retry finds the pull request merged and only launches the candidate.
        await store.SaveAsync(ct).ConfigureAwait(false);
        await LaunchCandidateAsync(update, readiness, integration, merge.CommitSha, ct).ConfigureAwait(false);
    }

    private async Task LaunchCandidateAsync(
        DependencyUpdate update, DependencyUpdateCandidateReadiness? readiness, string integration, string? commit, CancellationToken ct)
    {
        var headline = $"{update.Branch} is merged into {integration}, but the candidate did not start.";
        if (string.IsNullOrWhiteSpace(commit))
        {
            await AttentionAsync(update, DependencyUpdateAttentionOutcome.CandidateNotStarted, headline,
                "The merge commit of its pull request is not recorded. Launch the candidate on the integration branch by hand.", true, ct).ConfigureAwait(false);
            return;
        }

        readiness ??= await candidates.CheckAsync(update.ProjectId, update.GitInternalRepoId, integration, ct).ConfigureAwait(false);
        var launch = readiness.Refusal is { } refusal
            ? new DependencyUpdateLaunch(null, refusal)
            : await candidates.LaunchAsync(readiness, integration, commit, update.Id, ct).ConfigureAwait(false);
        if (launch.Refusal is { } notStarted)
        {
            await AttentionAsync(update, DependencyUpdateAttentionOutcome.CandidateNotStarted, headline,
                $"Merge commit {commit}. {notStarted} The platform tries the launch again at each pass until it starts.", false, ct).ConfigureAwait(false);
            return;
        }

        update.Status = DependencyUpdateStatus.Merged;
        var merged = DependencyUpdateLeftBehind.Without(update.Reason) is { } said && said.StartsWith("Merged into ", StringComparison.Ordinal)
            ? said
            : $"Merged into {integration} at {commit}.";
        update.Reason = Keep($"{merged} Candidate '{readiness.PipelineName}' run #{launch.RunId} launched on {integration} at {commit}; "
                             + "a deployment to production still waits for its approval.", update.Reason);
        await notices.ReadyAsync(update, DependencyUpdateReadyOutcome.MergedCandidateLaunched, update.Reason, ct).ConfigureAwait(false);
        Settle(update);
        await store.SaveAsync(ct).ConfigureAwait(false);
        logger.LogInformation("Dependency update {UpdateId}: merged into {Branch}, candidate run {RunId}", update.Id, integration, launch.RunId);
    }

    /// <summary>Marks the update as needing attention and tells the subscribers, once per problem: the same problem met again at the next
    /// pass (same headline) sends nothing. <paramref name="settle"/> ends the step for good (nothing left to retry).</summary>
    private async Task AttentionAsync(
        DependencyUpdate update, DependencyUpdateAttentionOutcome outcome, string headline, string detail, bool settle, CancellationToken ct)
    {
        if (Said(update, headline)) return;
        update.Status = DependencyUpdateStatus.NeedsAttention;
        update.Reason = Keep($"{headline} {detail}", update.Reason);
        update.UpdatedAt = Now();
        if (settle) Settle(update);
        await notices.AttentionAsync(update, outcome, update.Reason, ct).ConfigureAwait(false);
        await store.SaveAsync(ct).ConfigureAwait(false);
        logger.LogInformation("Dependency update {UpdateId} needs attention ({Outcome}): {Reason}", update.Id, outcome, update.Reason);
    }

    private static bool ToldRed(DependencyUpdate update) => update.Reason?.Contains(RedRun, StringComparison.Ordinal) == true;

    private static bool Said(DependencyUpdate update, string headline) =>
        update.Status == DependencyUpdateStatus.NeedsAttention && update.Reason is { } said && said.StartsWith(headline, StringComparison.Ordinal);

    private void Settle(DependencyUpdate update)
    {
        update.ReadyHandledAt = Now();
        update.UpdatedAt = update.ReadyHandledAt.Value;
    }

    private DateTime Now() => timeProvider.GetUtcNow().UtcDateTime;

    /// <summary>The new reason, which keeps what the bump left behind (<see cref="DependencyUpdateLeftBehind"/>) at its end.</summary>
    private static string Keep(string text, string? reasonBefore) =>
        DependencyUpdateLeftBehind.Keep(text, DependencyUpdateLeftBehind.Of(reasonBefore), MaxReasonLength)!;

    internal static string Title(DependencyUpdate update) => $"Update {update.PackageName} to {update.TargetVersion} ({update.Advisory})";

    internal static string Description(DependencyUpdate update, string target) =>
        $"{update.Advisory}: {update.PackageName} moves from {update.FromVersion} to {update.TargetVersion}. Opened by Aetheus because the CI and the QA "
        + $"of {update.Branch} at {update.CommitSha} both succeeded."
        + (update.IsMajorUpgrade
            ? " This update crosses a major version: read the release notes, then review and merge it by hand. Aetheus never merges it."
            : $" Aetheus merges it into {target} itself and launches the project's candidate there (decision of 2026-12-09); a deployment to "
              + "production still waits for its approval.");
}
