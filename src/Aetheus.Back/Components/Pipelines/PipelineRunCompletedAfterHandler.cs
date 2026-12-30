// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Git;
using Aetheus.Back.Components.Pipelines.Events;
using Aetheus.Back.Services.DomainEvents;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Recette R-40: when a run ends, starts every pipeline that declares <c>trigger: after</c> with an <c>after:</c> block
/// naming the run's pipeline (and its project), in the run's own organization only. <c>when: completed</c> (the default)
/// starts on any end, so a failed upstream nightly does not block the next one; <c>when: success</c> only on a success.
/// The started run is launched as an <c>on_success:</c> follow-up is (authorized against its own owner, first stage
/// dispatched after), on its own source branch, and carries its upstream in <c>UPSTREAM_RUN_ID</c> and the other
/// <c>UPSTREAM_*</c> variables. Once per upstream run: its idempotency key names the upstream run and the target, so a
/// redelivered completion returns the run already started instead of a second one. The upstream chain and its depth
/// limit are the ones of <c>on_success:</c>. A follower with an active run is skipped as the scheduler skips an
/// occurrence, unless it asks for <c>supersede_running: true</c>, which cancels the active run first. A follow-up that
/// cannot start leaves a failed run on the FOLLOWER carrying the reason, told to the follower's project subscribers;
/// nothing is written on the upstream run, whose readers may not see the follower's project. D21-29: a follower whose
/// block bounds its start (<c>not_after</c>, the end of its night window) is not started when the upstream ends outside
/// that window: it is skipped for that night, never started in the daytime, and the reason is written to the audit log
/// (<c>PipelineAfterSkippedOutsideWindow</c>, on the follower) and the log, never as a failed run.
/// </summary>
public sealed class PipelineRunCompletedAfterHandler(
    IPipelineRepository repo,
    IPipelineAfterTriggerRepository afterTriggers,
    IPipelineAutoTriggerRepository autoTriggers,
    IPipelineRunService runService,
    ILogger<PipelineRunCompletedAfterHandler> logger,
    IAuditService? audit = null,
    TimeProvider? clock = null)
    : IDomainEventHandler<PipelineRunCompletedEvent>
{
    // The depth cap of on_success: chaining (PipelineRunCompletedDownstreamHandler), a backstop when no node repeats.
    private const int MaxChainDepth = 10;

    /// <summary>The launch key of the follow-up of <paramref name="upstreamRunId"/> on <paramref name="targetPipelineId"/>.</summary>
    internal static string IdempotencyKey(int upstreamRunId, int targetPipelineId) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"after:{upstreamRunId}:{targetPipelineId}");

    public async Task HandleAsync(PipelineRunCompletedEvent domainEvent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        if (!domainEvent.Status.IsTerminal()) return;

        var upstream = await afterTriggers.GetRunPipelineAsync(domainEvent.PipelineRunId, ct).ConfigureAwait(false);
        if (upstream is null) return; // only a pipeline of a project can be named by an after: block
        var followers = await afterTriggers.GetFollowersAsync(upstream.OrganizationId, ct).ConfigureAwait(false);
        var targets = followers
            .Select(follower => (Follower: follower, Definition: YamlParsingHelper.ParseAndValidate(follower.YamlDefinition)))
            .Where(item => item.Definition is { After: { } after } definition
                && PipelineAfterTriggers.IsAfterTrigger(definition.Trigger)
                && PipelineAfterTriggers.References(after, item.Follower.ProjectName, upstream.ProjectName, upstream.PipelineName))
            .ToList();
        if (targets.Count == 0) return;

        var run = await repo.GetPipelineRunWithPipelineAsync(domainEvent.PipelineRunId, ct).ConfigureAwait(false);
        if (run is null) return;
        if (DependencyUpdateBranch.IsOurs(run.BranchName))
        {
            // PLAN-007: a run that tests a dependency update branch starts nothing that follows it.
            logger.LogInformation(
                "after: followers of run {RunId} not started: it tests the dependency update branch {Branch}", run.Id, run.BranchName);
            return;
        }

        var chain = new List<int>(PipelineUpstreamChain.Read(run.AdditionalVariablesJson)) { upstream.PipelineId };
        foreach (var (follower, definition) in targets)
        {
            if (!PipelineAfterTriggers.FiresOn(definition!.After!, domainEvent.Outcome))
            {
                logger.LogInformation(
                    "Pipeline {TargetId} follows {Upstream} on success only; run {RunId} ended {Status}, nothing started",
                    follower.PipelineId, upstream.PipelineName, run.Id, domainEvent.Outcome);
                continue;
            }

            if (PipelineAfterTriggers.OutsideStartWindow(definition.After!, (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime)
                is { } outside)
            {
                await SkipOutsideWindowAsync(follower, upstream, run.Id, run.BuildNumber, outside, ct).ConfigureAwait(false);
                continue;
            }

            await StartFollowerAsync(follower, definition, upstream, run.Id, run.BuildNumber, domainEvent.Outcome, chain, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>D21-29: the follower is not started tonight: the upstream ended outside its night window. Visible in the
    /// audit log of the follower, not as a failed run (nothing failed: the night is over).</summary>
    private async Task SkipOutsideWindowAsync(
        PipelineAfterFollower follower, PipelineAfterIdentity upstream, int upstreamRunId, int upstreamBuildNumber, string reason,
        CancellationToken ct)
    {
        var details = $"{follower.PipelineName} | after {upstream.PipelineName} #{upstreamBuildNumber} (run {upstreamRunId}): {reason}";
        logger.LogInformation("after: pipeline {TargetId} ({Name}) not started after run {RunId} of {Upstream}: {Reason}",
            follower.PipelineId, follower.PipelineName, upstreamRunId, upstream.PipelineName, reason);
        if (audit is not null)
            await audit.LogAsync(SkippedOutsideWindowAction, "Pipeline", follower.PipelineId, details, ct).ConfigureAwait(false);
    }

    /// <summary>The audit action of a follower skipped for the night (D21-29).</summary>
    internal const string SkippedOutsideWindowAction = "PipelineAfterSkippedOutsideWindow";

    private async Task StartFollowerAsync(
        PipelineAfterFollower follower, PipelineYamlDefinition definition, PipelineAfterIdentity upstream,
        int upstreamRunId, int upstreamBuildNumber, PipelineStatus upstreamStatus, IReadOnlyCollection<int> chain,
        CancellationToken ct)
    {
        var key = IdempotencyKey(upstreamRunId, follower.PipelineId);
        if (await repo.FindChildRunIdByIdempotencyKeyAsync(upstreamRunId, key, ct).ConfigureAwait(false) is { } existing)
        {
            logger.LogInformation(
                "after: pipeline {TargetId} was already started by run {RunId} (run {Existing}), not started again",
                follower.PipelineId, upstreamRunId, existing);
            return;
        }

        var vars = Variables(upstream, upstreamRunId, upstreamStatus, chain);
        var source = $"after:{upstream.PipelineName}#{upstreamBuildNumber}";
        if (chain.Contains(follower.PipelineId))
        {
            await RefuseAsync(follower, source, vars, PipelineProblem.Of(
                PipelineProblemCodes.DownstreamCycle,
                $"pipeline {follower.PipelineId} is already in the upstream chain [{string.Join(",", chain)}], cycle refused",
                ("pipeline", follower.PipelineId), ("upstream", string.Join(",", chain))), ct).ConfigureAwait(false);
            return;
        }

        if (chain.Count >= MaxChainDepth)
        {
            await RefuseAsync(follower, source, vars, PipelineProblem.Of(
                PipelineProblemCodes.DownstreamDepthLimit,
                $"the upstream chain depth {chain.Count} reached the limit {MaxChainDepth}",
                ("depth", chain.Count), ("limit", MaxChainDepth)), ct).ConfigureAwait(false);
            return;
        }

        if (!await MakeRoomAsync(follower, definition, upstreamRunId, ct).ConfigureAwait(false)) return;

        PipelineChainedRunOutcome outcome;
        try
        {
            outcome = await runService.TriggerChainedRunAsync(follower.PipelineId, vars, ct, key).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Mandatory catch: the launch checks refuse by throwing, that is the reason to record on the follower, and
            // the next follower must still start.
            await RefuseAsync(follower, source, vars, PipelineProblem.Of(
                PipelineProblemCodes.DownstreamLaunchRefused, $"the launch was refused: {ex.Message}", ("detail", ex.Message)),
                ct, (ex as BadRequestException)?.Problems).ConfigureAwait(false);
            return;
        }

        if (outcome.Run is null)
        {
            await RefuseAsync(follower, source, vars,
                outcome.Problem ?? PipelineProblem.Of(PipelineProblemCodes.DownstreamNoReason, "no reason was given"),
                ct, outcome.Inner).ConfigureAwait(false);
            return;
        }

        logger.LogInformation(
            "after: pipeline {TargetId} started as run {Started} after run {RunId} of {Upstream} ended {Status}",
            follower.PipelineId, outcome.Run.Id, upstreamRunId, upstream.PipelineName, upstreamStatus);
    }

    /// <summary>False when the follower has an active run and does not supersede it: the follow-up is skipped, as the
    /// scheduler skips an occurrence. With <c>supersede_running: true</c> the active runs are cancelled first.</summary>
    private async Task<bool> MakeRoomAsync(
        PipelineAfterFollower follower, PipelineYamlDefinition definition, int upstreamRunId, CancellationToken ct)
    {
        if (!await autoTriggers.HasActiveRunAsync(follower.PipelineId, ct).ConfigureAwait(false)) return true;
        if (definition.SupersedeRunning != true)
        {
            logger.LogInformation(
                "after: pipeline {TargetId} ({Name}) not started after run {RunId}: a run of it is still active",
                follower.PipelineId, follower.PipelineName, upstreamRunId);
            return false;
        }

        var active = await autoTriggers.GetActiveRunIdsAsync(follower.PipelineId, ct).ConfigureAwait(false);
        foreach (var activeRunId in active)
            await runService.CancelRunAsync(
                activeRunId, PipelineRunCancellation.BySystem("Superseded by a newer upstream run (after:)"), ct).ConfigureAwait(false);
        logger.LogInformation(
            "after: supersede_running cancelled {Count} active run(s) of pipeline {TargetId}", active.Count, follower.PipelineId);
        return true;
    }

    private static Dictionary<string, string> Variables(
        PipelineAfterIdentity upstream, int upstreamRunId, PipelineStatus status, IReadOnlyCollection<int> chain) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["UPSTREAM_RUN_ID"] = upstreamRunId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["UPSTREAM_PIPELINE"] = upstream.PipelineName,
            ["UPSTREAM_PROJECT"] = upstream.ProjectName,
            ["UPSTREAM_STATUS"] = status.ToString(),
            ["UPSTREAM_CHAIN"] = string.Join(",", chain),
            ["BUILD_TRIGGEREDBY"] = $"after:{upstream.PipelineName}#{upstreamRunId}"
        };

    /// <summary>R-36 for a follow-up: the refusal is a failed run of the follower with its reason, told to its project's
    /// subscribers. Never throws: the upstream run is over and the next follower must still start.</summary>
    private async Task RefuseAsync(
        PipelineAfterFollower follower, string source, IReadOnlyDictionary<string, string> vars, PipelineProblem reason,
        CancellationToken ct, IReadOnlyList<ProblemDto>? inner = null)
    {
        logger.LogWarning("after: pipeline {TargetId} ({Name}) not started: {Reason}", follower.PipelineId, follower.PipelineName, reason.English);
        try
        {
            await runService.RecordRefusedAutomatedLaunchAsync(
                follower.PipelineId, source, reason.English, vars, ct,
                inner is { Count: > 0 } ? inner : [reason.ToDto()]).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Mandatory catch: recording is best effort, see above.
            logger.LogWarning(ex, "The refused after: follow-up of pipeline {TargetId} could not be recorded", follower.PipelineId);
        }
    }
}
