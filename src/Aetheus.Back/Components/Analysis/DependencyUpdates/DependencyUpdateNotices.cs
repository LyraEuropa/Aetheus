// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.Notifications;

namespace Aetheus.Back.Components.Analysis.DependencyUpdates;

/// <summary>What the step after a green CI and QA did, as the notification words it (the <c>Outcome</c> row of the mail).</summary>
internal enum DependencyUpdateReadyOutcome
{
    /// <summary>A major upgrade: its pull request is open for the user's review, never merged automatically.</summary>
    PullRequestOpened,
    PullRequestToOpenOnOrigin,

    /// <summary>Decision of 2026-12-09: merged into the integration branch, and the project's candidate launched there.</summary>
    MergedCandidateLaunched
}

/// <summary>Decision of 2026-12-09: why an update stopped on its way to the merge, as the notification words it (the <c>Outcome</c> row
/// of the mail). None of them is a failure of the update: its branch is kept and the detail says what is retried or needed.</summary>
internal enum DependencyUpdateAttentionOutcome
{
    RunFailed,
    IntegrationConflict,
    MergeFailed,
    CandidateNotStarted,
    MergeNotAuthorized,
    BranchGone
}

/// <summary>O-23: why Aetheus cannot move a vulnerable dependency on its own, as the notification words it (the <c>Outcome</c> row of the
/// mail). Each comes with the exact edit to make by hand (<c>Instruction</c>).</summary>
internal enum DependencyUpdateManualOutcome
{
    /// <summary>No version fixes the packages yet: one notice per project and pass lists them (<see cref="DependencyUpdateNotices.NoFixAsync"/>).</summary>
    NoFixedVersion,

    /// <summary>The update was refused before anything was written: the bump or the pin, the license, the repository (see the detail).</summary>
    BumpRefused,

    /// <summary>The bump was planned but its branch could not be written.</summary>
    BranchNotWritten,

    /// <summary>NuGet audit flags the package in a run of the project, but the project inventory does not hold it, so no update can start.</summary>
    NotInInventory
}

/// <summary>What retiring the branch of a resolved update did, as the notification words it (the <c>Outcome</c> row of the mail).</summary>
internal enum DependencyUpdateClosedOutcome
{
    BranchDeleted,
    BranchAlreadyGone,
    BranchKeptMirror,
    BranchKeptProtected
}

/// <summary>
/// R-30: the result of an update as a notification event of its project, which the notification service sends to the platform rules and
/// to the e-mail of the subscribers of the project (the same mechanism, templates and localization as every other event). The recipients
/// are never chosen here.
/// </summary>
internal sealed class DependencyUpdateNotices(INotificationService notifications, DependencyUpdateRepository repository)
{
    public async Task ReadyAsync(DependencyUpdate update, DependencyUpdateReadyOutcome outcome, string? detail, CancellationToken ct) =>
        await notifications.SendEventAsync(
            NotificationEventTypes.DependencyUpdateReady, await PayloadAsync(update, outcome.ToString(), detail, ct).ConfigureAwait(false), ct)
            .ConfigureAwait(false);

    public async Task AttentionAsync(DependencyUpdate update, DependencyUpdateAttentionOutcome outcome, string detail, CancellationToken ct) =>
        await notifications.SendEventAsync(
            NotificationEventTypes.DependencyUpdateAttention, await PayloadAsync(update, outcome.ToString(), detail, ct).ConfigureAwait(false), ct)
            .ConfigureAwait(false);

    public async Task ClosedAsync(DependencyUpdate update, DependencyUpdateClosedOutcome outcome, string? detail, CancellationToken ct) =>
        await notifications.SendEventAsync(
            NotificationEventTypes.DependencyUpdateClosed, await PayloadAsync(update, outcome.ToString(), detail, ct).ConfigureAwait(false), ct)
            .ConfigureAwait(false);

    /// <summary>O-23: the update cannot be made by Aetheus; <paramref name="instruction"/> is the exact edit to make by hand.</summary>
    public async Task ManualAsync(DependencyUpdate update, DependencyUpdateManualOutcome outcome, string? detail, string instruction, CancellationToken ct)
    {
        var payload = await PayloadAsync(update, outcome.ToString(), detail, ct).ConfigureAwait(false);
        payload["Instruction"] = instruction;
        await notifications.SendEventAsync(NotificationEventTypes.DependencyUpdateManual, payload, ct).ConfigureAwait(false);
    }

    /// <summary>O-23: the matches of one project no version fixes yet, told in one notice (a first pass over many of them sends one mail per
    /// project, not one per package): each package with its version and advisory, and what to do until a fix is published.</summary>
    public async Task NoFixAsync(int projectId, IReadOnlyList<DependencyUpdate> updates, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(updates);
        if (updates.Count == 0) return;
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["ProjectId"] = projectId,
            ["ProjectName"] = await repository.GetProjectNameAsync(projectId, ct).ConfigureAwait(false),
            ["Packages"] = updates.Select(update => $"{update.PackageName} {update.FromVersion} ({update.Advisory})").ToList(),
            ["Outcome"] = nameof(DependencyUpdateManualOutcome.NoFixedVersion),
            ["Instruction"] = NoFixInstruction
        };
        await notifications.SendEventAsync(NotificationEventTypes.DependencyUpdateManual, payload, ct).ConfigureAwait(false);
    }

    internal const string NoFixInstruction =
        "No version fixes these packages yet: Aetheus checks again at every pass and opens each update as soon as a fixed version is published. "
        + "Until then, apply the workaround each advisory gives, or replace or remove a package if the risk cannot wait.";

    private async Task<Dictionary<string, object?>> PayloadAsync(DependencyUpdate update, string outcome, string? detail, CancellationToken ct)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["ProjectId"] = update.ProjectId,
            ["ProjectName"] = await repository.GetProjectNameAsync(update.ProjectId, ct).ConfigureAwait(false),
            ["PackageName"] = update.PackageName,
            ["FromVersion"] = update.FromVersion,
            // An update no version fixes yet has no target: no row rather than its waiting key.
            ["TargetVersion"] = DependencyUpdateWaitingTarget.Real(update.TargetVersion),
            ["Advisory"] = update.Advisory,
            ["Branch"] = update.Branch,
            ["Outcome"] = outcome
        };
        if (!string.IsNullOrWhiteSpace(detail)) payload["Detail"] = detail;
        return payload;
    }
}
