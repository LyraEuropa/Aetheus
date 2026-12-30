// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Reads the plan from the pipeline YAML mirror (nothing about a schedule is stored apart). The
/// engine's own rule decides what is live: only <see cref="PipelineTriggerType.Schedule"/> fires. A
/// disabled task is therefore listed without occurrences or next run, so it never counts as an overlap.
/// Overlaps are computed among the tasks the caller may read: a pipeline it cannot read stays invisible,
/// including through the overlap minutes of the others.
/// </summary>
internal sealed class PipelineSchedulePlanService(
    IPipelineScheduleRepository repository,
    ServerActionPlanReader serverActionReader,
    IPipelineGitService pipelineGit,
    TimeProvider clock) : IPipelineSchedulePlanService
{
    /// <summary>One pipeline of the plan with the schedule that is drawn: the one of its mirrored definition, or of the
    /// branch the reader chose (recette R-5). <see cref="ChosenMissing"/>: the chosen branch has no readable definition, the
    /// own one is drawn.
    /// <see cref="After"/> (recette R-40): the pipeline starts after another one, drawn by <see cref="PipelineSchedulePlanChains"/>.</summary>
    private sealed record Candidate(
        PipelineScheduleRow Row, string? Cron, bool Enabled, string? Branch, bool Chosen, bool ChosenMissing,
        PipelineAfterTrigger? After = null);

    private static readonly DateTime EarliestUtc = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime LatestUtc = new(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public async Task<SchedulePlanDto> GetPlanAsync(
        int organizationId, DateTime from, DateTime to, IReadOnlyCollection<int>? accessiblePipelineIds,
        ServerActionScope serverActions, IReadOnlyDictionary<int, string>? sourceBranches, CancellationToken ct)
    {
        var fromUtc = ScheduleOccurrenceExpander.AsUtc(from);
        var toUtc = ScheduleOccurrenceExpander.AsUtc(to);
        Validate(organizationId, fromUtc, toUtc);
        var plan = new SchedulePlanDto { OrganizationId = organizationId, FromUtc = fromUtc, ToUtc = toUtc };
        var actions = await serverActionReader.ReadAsync(organizationId, serverActions, fromUtc, toUtc, ct).ConfigureAwait(false);
        if (accessiblePipelineIds is { Count: 0 } && actions.Count == 0)
        {
            return plan;
        }

        var rows = accessiblePipelineIds is { Count: 0 }
            ? []
            : await repository.GetCandidatesAsync(organizationId, accessiblePipelineIds, ct).ConfigureAwait(false);
        var scheduled = await ReadCandidatesAsync(rows, sourceBranches, ct).ConfigureAwait(false);
        var durations = await GetDurationsAsync([.. scheduled.Select(item => item.Row.Id)], ct).ConfigureAwait(false);
        var lastRuns = await repository
            .GetLastRunsAsync([.. scheduled.Select(item => item.Row.Id)], ct).ConfigureAwait(false);
        var capacity = await repository.GetExecutionCapacityAsync(organizationId, ct).ConfigureAwait(false);
        var now = clock.GetUtcNow().UtcDateTime;
        // R-40: the pipelines started after another one are placed after it once every task is built.
        var tasks = PipelineSchedulePlanChains.Resolve([.. scheduled
            .Select(item => (BuildTask(item.Row, item.Cron, durations, fromUtc, toUtc, now, item) with { LastRun = lastRuns.GetValueOrDefault(item.Row.Id) },
                item.Row.ProjectName))]);
        // R-8: the CVE watch uses no runner of the organization, it is listed beside the others but counted in no overlap.
        var counted = actions.Where(action => ServerActionDefaults.CountsInOverlaps(action.Kind)).ToList();
        var (filledTasks, filledActions) = ScheduleOverlapFinder.Fill(tasks, counted, capacity);
        return plan with
        {
            ExecutionCapacity = capacity,
            Tasks = filledTasks,
            ServerActions = [.. filledActions, .. actions.Where(action => !ServerActionDefaults.CountsInOverlaps(action.Kind))]
        };
    }

    public async Task<PipelineScheduleTarget?> FindTargetAsync(int pipelineId, CancellationToken ct)
    {
        var row = await repository.GetTargetAsync(pipelineId, ct).ConfigureAwait(false);
        return row is null
            ? null
            : new PipelineScheduleTarget(row.Id, row.Name, row.YamlDefinition, row.OrganizationId > 0 ? row.OrganizationId : null);
    }

    public async Task<SchedulePreviewDto> PreviewAsync(
        PipelineScheduleTarget target, ScheduleFrequencySpec proposal, DateTime from, DateTime to,
        IReadOnlyCollection<int>? accessiblePipelineIds, CancellationToken ct)
    {
        var fromUtc = ScheduleOccurrenceExpander.AsUtc(from);
        var toUtc = ScheduleOccurrenceExpander.AsUtc(to);
        ValidateWindow(fromUtc, toUtc);
        var cron = ScheduleFrequencyCodec.Encode(proposal);
        if (cron is null || !ScheduleOccurrenceExpander.IsFiredByTheEngine(cron))
        {
            throw new BadRequestException("This frequency and time cannot be written as a schedule.");
        }

        var others = await GetOtherEnabledAsync(target, accessiblePipelineIds, ct).ConfigureAwait(false);
        var durations = await GetDurationsAsync([target.PipelineId, .. others.Select(item => item.Row.Id)], ct).ConfigureAwait(false);
        var now = clock.GetUtcNow().UtcDateTime;
        // The proposal replaces the pipeline's present schedule: it is built as an enabled task of its own.
        var proposed = BuildTask(
            new PipelineScheduleRow(target.PipelineId, target.Name, PipelineTriggerType.Schedule, target.YamlDefinition),
            cron, durations, fromUtc, toUtc, now);
        var otherTasks = others.Select(item => BuildTask(item.Row, item.Cron, durations, fromUtc, toUtc, now)).ToList();
        // The same capacity as the plan: runs side by side within it are not an overlap.
        var capacity = target.OrganizationId is { } organizationId
            ? await repository.GetExecutionCapacityAsync(organizationId, ct).ConfigureAwait(false)
            : 1;
        var filled = ScheduleOverlapFinder.Fill([proposed, .. otherTasks], capacity)[0];
        return new SchedulePreviewDto
        {
            PipelineId = target.PipelineId,
            FromUtc = fromUtc,
            ToUtc = toUtc,
            Proposal = filled,
            Overlaps = OverlapsOf(proposed, otherTasks, filled),
            YamlError = PipelineScheduleChange.PrepareExpression(target.YamlDefinition, cron, enabled: true).Error
        };
    }

    // The tasks the engine fires, among those the caller may read, without the previewed pipeline.
    private async Task<List<(PipelineScheduleRow Row, string? Cron)>> GetOtherEnabledAsync(
        PipelineScheduleTarget target, IReadOnlyCollection<int>? accessiblePipelineIds, CancellationToken ct)
    {
        if (target.OrganizationId is not { } organizationId || accessiblePipelineIds is { Count: 0 })
        {
            return [];
        }

        var rows = await repository.GetCandidatesAsync(organizationId, accessiblePipelineIds, ct).ConfigureAwait(false);
        return rows
            .Where(row => row.TriggerType == PipelineTriggerType.Schedule && row.Id != target.PipelineId)
            .Select(row => (Row: row, Cron: PipelineScheduleReader.Read(row.YamlDefinition)?.Schedule))
            .ToList();
    }

    // One pair at a time, so that a pipeline listed overlaps the proposal itself and not a third task. Only the
    // proposal's runs that exceed the capacity (the ones the filled proposal flags) count: with room to spare for
    // both, two runs side by side are not listed.
    private static List<ScheduleOverlapDto> OverlapsOf(ScheduledTaskDto proposed, List<ScheduledTaskDto> others, ScheduledTaskDto filledProposal)
    {
        var overCapacity = filledProposal.Occurrences.Where(occurrence => occurrence.OverlapMinutes > 0).Select(occurrence => occurrence.StartUtc).ToHashSet();
        return
        [
        .. others
            .Select(other => (Other: other, Runs: ScheduleOverlapFinder.Fill([proposed, other])[0].Occurrences
                .Where(occurrence => occurrence.OverlapMinutes > 0 && overCapacity.Contains(occurrence.StartUtc)).ToList()))
            .Where(pair => pair.Runs.Count > 0)
            .Select(pair => new ScheduleOverlapDto
            {
                PipelineId = pair.Other.PipelineId,
                PipelineName = pair.Other.PipelineName,
                OverlapMinutes = pair.Runs.Sum(occurrence => occurrence.OverlapMinutes),
                OverlappingRuns = pair.Runs.Count
            })
            .OrderByDescending(overlap => overlap.OverlapMinutes)
            .ThenBy(overlap => overlap.PipelineName, StringComparer.Ordinal)
            .ThenBy(overlap => overlap.PipelineId)
        ];
    }

    private static void Validate(int organizationId, DateTime fromUtc, DateTime toUtc)
    {
        if (organizationId <= 0)
        {
            throw new BadRequestException("The organization is required.");
        }

        ValidateWindow(fromUtc, toUtc);
    }

    private static void ValidateWindow(DateTime fromUtc, DateTime toUtc)
    {
        if (fromUtc >= toUtc)
        {
            throw new BadRequestException("The start of the window must be before its end.");
        }

        if (fromUtc < EarliestUtc || toUtc > LatestUtc)
        {
            throw new BadRequestException(
                $"The window must stay between {EarliestUtc.Year} and {LatestUtc.Year}.");
        }

        if (toUtc - fromUtc > TimeSpan.FromDays(ScheduleDefaults.MaxWindowDays))
        {
            throw new BadRequestException($"The window cannot exceed {ScheduleDefaults.MaxWindowDays} days.");
        }
    }

    /// <summary>
    /// The pipelines of the plan with the schedule drawn for each. The mirrored definition tells it, unless the reader chose a
    /// branch for the pipeline (recette R-5): its definition is then read from the project's repository on that branch, as the
    /// pipeline's own source branch is read, and its <c>trigger:</c> and <c>schedule:</c> decide. The choice is never stored.
    /// A choice on a pipeline that has no repository to read, or a branch with no readable definition of it, leaves the
    /// pipeline's own schedule drawn and says so (<see cref="ScheduledTaskDto.ChosenBranchMissing"/>). Scheduled for the engine
    /// stays listed even with an unreadable YAML; a manual pipeline with no schedule value is not part of the plan, unless its
    /// card carries a choice: it stays, so the reader can choose back.
    /// </summary>
    private async Task<List<Candidate>> ReadCandidatesAsync(
        List<PipelineScheduleRow> rows, IReadOnlyDictionary<int, string>? sourceBranches, CancellationToken ct)
    {
        List<Candidate> candidates = [];
        foreach (var row in rows)
        {
            var ownInfo = PipelineScheduleReader.Read(row.YamlDefinition);
            var own = ownInfo?.Schedule;
            var ownEnabled = row.TriggerType == PipelineTriggerType.Schedule;
            var ownAfter = row.TriggerType == PipelineTriggerType.Downstream && ownInfo is { IsChained: true } ? ownInfo.After : null;
            var candidate = new Candidate(row, own, ownEnabled, row.SourceBranch, false, false, ownAfter);
            if (sourceBranches is not null && sourceBranches.TryGetValue(row.Id, out var branch)
                && !string.Equals(branch, row.SourceBranch, StringComparison.Ordinal))
            {
                var yaml = row.ProjectId is { } projectId
                    ? await pipelineGit.ReadProjectPipelineYamlAsync(projectId, row.Name, ct, branch, row.SourceRepositoryId).ConfigureAwait(false)
                    : null;
                var info = PipelineScheduleReader.Read(yaml);
                candidate = info is null
                    ? candidate with { Branch = branch, ChosenMissing = true }
                    : candidate with
                    {
                        Cron = info.Schedule,
                        Enabled = info.IsScheduled,
                        Branch = branch,
                        Chosen = true,
                        After = info.IsChained ? info.After : null
                    };
            }

            if (candidate.Enabled || candidate.Cron is not null || candidate.Chosen || candidate.ChosenMissing || candidate.After is not null)
            {
                candidates.Add(candidate);
            }
        }

        return candidates;
    }

    /// <summary>The duration of each pipeline: the execution time of its latest successful run (no average, user decision
    /// 2026-11-27); with none, the execution time of its latest completed run whatever its end, so that a pipeline whose runs
    /// all failed still shows a real time; a pipeline with no completed run is absent (the planned default applies).</summary>
    private async Task<Dictionary<int, (int Minutes, ScheduleDurationSource Source)>> GetDurationsAsync(List<int> pipelineIds, CancellationToken ct)
    {
        var lastSuccess = await repository.GetLastSuccessMinutesAsync(pipelineIds, ct).ConfigureAwait(false);
        var durations = lastSuccess.ToDictionary(pair => pair.Key, pair => (pair.Value, ScheduleDurationSource.LastSuccess));
        List<int> withoutSuccess = [.. pipelineIds.Where(id => !lastSuccess.ContainsKey(id)).Distinct()];
        if (withoutSuccess.Count == 0)
        {
            return durations;
        }

        var lastCompleted = await repository.GetLastCompletedMinutesAsync(withoutSuccess, ct).ConfigureAwait(false);
        foreach (var (pipelineId, minutes) in lastCompleted)
        {
            durations[pipelineId] = (minutes, ScheduleDurationSource.LastRun);
        }

        return durations;
    }

    private static ScheduledTaskDto BuildTask(
        PipelineScheduleRow row, string? cron, Dictionary<int, (int Minutes, ScheduleDurationSource Source)> durations,
        DateTime fromUtc, DateTime toUtc, DateTime now, Candidate? candidate = null)
    {
        // R-40: a pipeline started after another one runs (it is on), but has no schedule of its own to expand: its
        // occurrences follow the pipeline it starts after (PipelineSchedulePlanChains).
        var after = candidate?.After;
        var enabled = after is not null || (candidate?.Enabled ?? row.TriggerType == PipelineTriggerType.Schedule);
        var (durationMinutes, durationSource) = durations.TryGetValue(row.Id, out var known)
            ? known
            : (ScheduleDefaults.PlannedMinutes, ScheduleDurationSource.Planned);
        durationMinutes = ScheduleDefaults.AtLeastMinimum(durationMinutes);
        var isPlanned = durationSource == ScheduleDurationSource.Planned;
        if (after is not null) cron = null;
        var expansion = enabled && after is null
            ? ScheduleOccurrenceExpander.ExpandBounded(cron, fromUtc, toUtc, durationMinutes)
            : new ScheduleExpansion([], false);
        var frequency = ScheduleFrequencyCodec.Decode(cron);
        return new ScheduledTaskDto
        {
            PipelineId = row.Id,
            PipelineName = row.Name,
            Enabled = enabled,
            CronExpression = cron ?? string.Empty,
            Frequency = frequency.Frequency,
            Day = frequency.Day,
            Hour = frequency.Hour,
            Minute = frequency.Minute,
            DurationMinutes = durationMinutes,
            IsPlanned = isPlanned,
            DurationSource = durationSource,
            NextRunUtc = enabled && after is null ? ScheduleOccurrenceExpander.NextOccurrence(cron, now) : null,
            Occurrences = expansion.Occurrences,
            OccurrencesTruncated = expansion.IsTruncated,
            SourceBranch = candidate?.Branch ?? row.SourceBranch,
            OwnSourceBranch = row.SourceBranch,
            CanChooseSourceBranch = row.ProjectId is not null,
            ChosenBranchMissing = candidate?.ChosenMissing ?? false,
            AfterPipelineName = after?.Pipeline.Trim(),
            AfterProjectName = after is null ? null : PipelineAfterTriggers.ProjectOf(after, row.ProjectName),
            AfterSuccessOnly = after is not null && PipelineAfterTriggers.SuccessOnly(after),
            AfterNotAfter = after?.NotAfter?.Trim(),
            AfterNotBefore = after?.NotBefore?.Trim(),
            AfterTimeZone = after?.TimeZone?.Trim()
        };
    }
}
