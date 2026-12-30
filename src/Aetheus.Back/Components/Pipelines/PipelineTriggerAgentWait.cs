// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>What a sweep decided for a trigger step that declares <c>skip_without_agent</c>.</summary>
internal enum AgentWaitDecision
{
    /// <summary>The block does not hold the step: none declared, an agent online, or one has picked the child.</summary>
    Proceed,

    /// <summary>No agent of the system is online, for less than the wait: the step stays as it is.</summary>
    Waiting,

    /// <summary>The step was skipped, or left Running meanwhile: the sweep must not read it further.</summary>
    Settled
}

/// <summary>
/// <c>skip_without_agent:</c> of a <c>type: trigger</c> step (<see cref="PipelineTriggerAgentWaitDefinition"/>, user decision
/// 2026-12-21): an optional child that needs an agent of one system is skipped, with its reason, when no agent of that system
/// is online, instead of waiting hours and failing. An agent that is online but busy is waited for as without the block.
/// <list type="bullet">
/// <item>As the step starts (<see cref="PipelineTriggerStepCoordinator"/>, <see cref="MustWaitForAgentAsync"/>): with no online
/// agent no child run is started, the step stays Running without a child and the sweep decides.</item>
/// <item>At each reconciliation sweep (<see cref="PipelineTriggerReconcileService"/>, <see cref="DecideAsync"/>): a step with no
/// child, or whose child no agent has picked, is skipped once no agent of the system has been online for the wait, as the
/// sweeps watched it (<see cref="PipelineTriggerAgentAbsence"/>); the time an agent is away for a planned reboot of its
/// machine does not count (<see cref="IServerRebootProgressReader.IsAnyAwayForPlannedRebootAsync"/>). The skip is one conditional update that an agent picking a
/// task of the child, or the child's completion, wins; the child run is cancelled after it.</item>
/// <item>A child left behind by an engine that stopped between the skip and the cancellation is cancelled by the next sweep
/// (<see cref="CancelAbandonedChildrenAsync"/>), and a run left with nothing to run is taken on
/// (<see cref="TakeOnSkippedRunsAsync"/>). The skip itself is never taken back.</item>
/// </list>
/// Once an agent has picked a task of the child, the step waits on it as any trigger step, its own timeout_seconds included.
/// One instance per sweep: it caches each parent run for that sweep.
/// </summary>
internal sealed partial class PipelineTriggerAgentWait(
    IPipelineRepository repo,
    IPipelineRunDefinitionParser definitions,
    IPipelineRunService runService,
    PipelineTriggerAgentAbsence absences,
    ILogger logger,
    IServerRebootProgressReader? reboots = null)
{
    private readonly Dictionary<int, (PipelineRun? Run, PipelineYamlDefinition? Definition)> _parents = [];

    [GeneratedRegex(@"\A\w+\z", RegexOptions.CultureInvariant)]
    private static partial Regex VariableName();

    /// <summary>Validation of the block, at save and launch: a system, a wait that is a whole number or a variable, and
    /// outputs named as run variables.</summary>
    internal static void Validate(ICollection<string> errors, PipelineStepDefinition step, string context)
    {
        if (step.SkipWithoutAgent is not { } wait) return;
        if (ParseOs(wait.Os) == OsType.Unknown)
            errors.Add($"Step '{step.Name}' in {context} skip_without_agent.os must be linux or windows, not '{wait.Os}'.");
        var seconds = wait.WaitSeconds?.Trim();
        if (!string.IsNullOrEmpty(seconds) && !seconds.Contains("$(", StringComparison.Ordinal)
            && !seconds.Contains("${{", StringComparison.Ordinal)
            && (!int.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                || value < 1 || value > PipelineTriggerAgentWaitDefinition.MaxWaitSeconds))
            errors.Add(
                $"Step '{step.Name}' in {context} skip_without_agent.wait_seconds must be a whole number of seconds from 1 to "
                + $"{PipelineTriggerAgentWaitDefinition.MaxWaitSeconds}, or a $(VARIABLE), not '{seconds}'.");
        foreach (var name in wait.Outputs.Keys.Where(name => !VariableName().IsMatch(name)))
            errors.Add($"Step '{step.Name}' in {context} skip_without_agent.outputs names '{name}', which is not a variable name.");
    }

    /// <summary>The system the block names; <see cref="OsType.Unknown"/> when it names none of the two.</summary>
    internal static OsType ParseOs(string? os) => os?.Trim().ToLowerInvariant() switch
    {
        "linux" => OsType.Linux,
        "windows" => OsType.Windows,
        _ => OsType.Unknown
    };

    /// <summary>The wait in seconds, its variables substituted; <see cref="PipelineTriggerAgentWaitDefinition.DefaultWaitSeconds"/>
    /// when it is empty or does not resolve to a whole number in range.</summary>
    internal static int ResolveWaitSeconds(PipelineTriggerAgentWaitDefinition wait, Dictionary<string, string> variables)
    {
        var text = PipelineRunHelpers.SubstituteVariables(wait.WaitSeconds ?? string.Empty, variables).Trim();
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
               && seconds is >= 1 and <= PipelineTriggerAgentWaitDefinition.MaxWaitSeconds
            ? seconds
            : PipelineTriggerAgentWaitDefinition.DefaultWaitSeconds;
    }

    /// <summary>The outputs the skipped step publishes, their values substituted; null when it declares none.</summary>
    internal static string? OutputsJson(PipelineTriggerAgentWaitDefinition wait, Dictionary<string, string> variables) =>
        wait.Outputs.Count == 0
            ? null
            : JsonSerializer.Serialize(wait.Outputs.ToDictionary(
                entry => entry.Key,
                entry => PipelineRunHelpers.SubstituteVariables(entry.Value ?? string.Empty, variables),
                StringComparer.OrdinalIgnoreCase));

    /// <summary>Whether an agent of <paramref name="os"/> able to run pipelines is online for <paramref name="parent"/>'s
    /// project, busy or not: enabled as a runner, able to build, in the organization of the pipeline, and for an imported
    /// pipeline (R-11) among the servers its project links.</summary>
    internal static async Task<bool> HasOnlineAgentAsync(IPipelineRepository repo, PipelineRun parent, OsType os, CancellationToken ct)
    {
        var organizationId = await repo.GetPipelineOrganizationIdAsync(parent.PipelineId, ct).ConfigureAwait(false);
        return await repo.HasOnlinePipelineRunnerAsync(os, organizationId, LinkedProjectId(parent), ct).ConfigureAwait(false);
    }

    private static int? LinkedProjectId(PipelineRun parent) =>
        parent.Pipeline is { IsExternalImport: true, ProjectId: { } projectId } ? projectId : null;

    /// <summary>User decision of 2026-12-21: an agent away for a planned reboot of its machine comes back within minutes, so
    /// that time does not count as an absence.</summary>
    private async Task<bool> IsAgentRebootingAsync(PipelineRun parent, OsType os, CancellationToken ct)
    {
        if (reboots is null) return false;
        var organizationId = await repo.GetPipelineOrganizationIdAsync(parent.PipelineId, ct).ConfigureAwait(false);
        var absent = await repo.FindAbsentPipelineRunnerIdsAsync(os, organizationId, LinkedProjectId(parent), ct).ConfigureAwait(false) ?? [];
        return await reboots.IsAnyAwayForPlannedRebootAsync(absent, ct).ConfigureAwait(false);
    }

    /// <summary>As the step starts: whether it must wait for an agent of its system, none being online, before any child run
    /// is started.</summary>
    internal static async Task<bool> MustWaitForAgentAsync(
        IPipelineRepository repo, PipelineRun run, PipelineStepDefinition stepDef, CancellationToken ct) =>
        ParseOs(stepDef.SkipWithoutAgent?.Os) is var os and not OsType.Unknown
        && !await HasOnlineAgentAsync(repo, run, os, ct).ConfigureAwait(false);

    /// <summary>One reading of a Running step, with its child run or none started yet: whether it goes on, still waits for an
    /// agent, or was skipped because none has been online for the wait.</summary>
    internal async Task<AgentWaitDecision> DecideAsync(PipelineStepRun step, DateTime now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(step);
        var (parent, definition) = await ParentAsync(step.PipelineRunId, ct).ConfigureAwait(false);
        var stepDefinition = StepDefinition(definition, step);
        if (parent is null || stepDefinition?.SkipWithoutAgent is not { } wait) return AgentWaitDecision.Proceed;
        var os = ParseOs(wait.Os);
        if (os == OsType.Unknown
            || step.TriggeredRunId is { } claimable && await repo.HasRunClaimedAgentWorkAsync(claimable, ct).ConfigureAwait(false)
            || await HasOnlineAgentAsync(repo, parent, os, ct).ConfigureAwait(false))
        {
            absences.Present(step.Id);
            return AgentWaitDecision.Proceed;
        }

        if (await IsAgentRebootingAsync(parent, os, ct).ConfigureAwait(false))
        {
            absences.Present(step.Id);
            return AgentWaitDecision.Waiting;
        }

        var variables = PipelineRunHelpers.DeserializeResolvedVariables(parent.ResolvedVariablesJson);
        var absent = absences.Absent(step.Id, now);
        if (absent < TimeSpan.FromSeconds(ResolveWaitSeconds(wait, variables))) return AgentWaitDecision.Waiting;

        var pipeline = PipelineRunHelpers.SubstituteVariables(stepDefinition.Pipeline ?? string.Empty, variables).Trim();
        var reason = await ReasonAsync(step, os, pipeline, (int)absent.TotalSeconds, ct).ConfigureAwait(false);
        absences.Present(step.Id);
        if (!await repo.TrySkipTriggerStepAsync(step.Id, step.TriggeredRunId, OutputsJson(wait, variables), reason.ToStored(), now, ct)
                .ConfigureAwait(false))
            return AgentWaitDecision.Settled;

        logger.LogWarning(
            "Trigger step {StepId} ({StepName}) of run {ParentRun} skipped, child run {ChildRun}: {Reason}",
            step.Id, step.StepName, step.PipelineRunId, step.TriggeredRunId, reason.English);
        await repo.AppendRunWarningsAsync(step.PipelineRunId, [reason.ToStored()], ct).ConfigureAwait(false);
        if (step.TriggeredRunId is { } childRunId)
            await CancelChildAsync(childRunId, step.PipelineRunId, step.StepName, ct).ConfigureAwait(false);
        await runService.AdvanceStageAsync(step.PipelineRunId, step.StageName, ct).ConfigureAwait(false);
        return AgentWaitDecision.Settled;
    }

    /// <summary>Cancels the children of skipped steps nobody asked to cancel yet (the engine stopped, or the cancellation
    /// failed, right after the skip), then lets the parent go on. Each is a step of its own: one that fails is logged and
    /// read again at the next sweep.</summary>
    internal async Task CancelAbandonedChildrenAsync(CancellationToken ct)
    {
        foreach (var child in await repo.GetAbandonedSkippedChildrenAsync(ct).ConfigureAwait(false) ?? [])
        {
            try
            {
                logger.LogWarning(
                    "Run {ChildRun} was left behind by the skip of trigger step {StepName} of run {ParentRun}; cancelling it",
                    child.ChildRunId, child.StepName, child.ParentRunId);
                await CancelChildAsync(child.ChildRunId, child.ParentRunId, child.StepName, ct).ConfigureAwait(false);
                await runService.AdvanceStageAsync(child.ParentRunId, child.StageName, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                logger.LogCritical(
                    ex, "Run {ChildRun}, left behind by the skip of a trigger step of run {ParentRun}, could not be cancelled; the next sweep retries",
                    child.ChildRunId, child.ParentRunId);
            }
        }
    }

    /// <summary>Takes on the runs a skip left with nothing to run and nothing under way: the skip ended their last step and
    /// the engine stopped, or the advance failed, before it could complete them. The scheduler recovery reads only the runs
    /// that still have a Pending step. One that fails is logged and read again at the next sweep.</summary>
    internal async Task TakeOnSkippedRunsAsync(CancellationToken ct)
    {
        foreach (var runId in await repo.GetRunsLeftAfterAgentSkipAsync(ct).ConfigureAwait(false) ?? [])
        {
            try
            {
                logger.LogWarning("Run {RunId} was left Running after the skip of its last trigger step; taking it on", runId);
                await runService.ReconcileRunAsync(runId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                logger.LogCritical(ex, "Run {RunId}, left Running after the skip of a trigger step, could not be taken on; the next sweep retries", runId);
            }
        }
    }

    // What was observed, never more: how long no agent was online, and what became of the child.
    private async Task<PipelineProblem> ReasonAsync(
        PipelineStepRun step, OsType os, string pipeline, int seconds, CancellationToken ct)
    {
        // The stored reason holds the names twice (parameters and English sentence) in a column of 1000 characters.
        var name = Shortened(step.StepName);
        pipeline = Shortened(pipeline);
        if (step.TriggeredRunId is not { } childRunId)
            return PipelineProblem.Of(
                PipelineProblemCodes.TriggerSkippedWithoutAgent,
                $"Skipped for lack of agent: no {os} agent able to run pipelines was online for {seconds} s, so pipeline '{pipeline}' was not launched.",
                ("step", name), ("os", os), ("pipeline", pipeline), ("seconds", seconds));
        var number = (await repo.GetRunNumbersAsync([childRunId], ct).ConfigureAwait(false)).GetValueOrDefault(childRunId);
        return PipelineProblem.Of(
            PipelineProblemCodes.TriggerSkippedChildCancelled,
            $"Skipped for lack of agent: no {os} agent able to run pipelines was online for {seconds} s, so run #{number} of pipeline '{pipeline}', which no agent had started, is cancelled.",
            ("step", name), ("os", os), ("pipeline", pipeline), ("seconds", seconds), ("run", number));
    }

    private static string Shortened(string name) => name.Length <= 120 ? name : name[..120];

    private async Task CancelChildAsync(int childRunId, int parentRunId, string stepName, CancellationToken ct)
    {
        var parentNumber = (await repo.GetRunNumbersAsync([parentRunId], ct).ConfigureAwait(false)).GetValueOrDefault(parentRunId);
        await runService.CancelRunAsync(
            childRunId,
            PipelineRunCancellation.BySystem(string.Create(
                CultureInfo.InvariantCulture,
                $"Trigger step '{stepName}' of run #{parentNumber} was skipped: no agent of the required system was online")),
            ct).ConfigureAwait(false);
    }

    private async Task<(PipelineRun? Run, PipelineYamlDefinition? Definition)> ParentAsync(int runId, CancellationToken ct)
    {
        if (_parents.TryGetValue(runId, out var cached)) return cached;
        var run = await repo.GetPipelineRunWithPipelineAsync(runId, ct).ConfigureAwait(false);
        var parent = (run, run?.Pipeline is null ? null : definitions.Parse(run));
        _parents[runId] = parent;
        return parent;
    }

    // The step definition the dispatcher used: the stage by name, the step by its name without a matrix leg suffix.
    private static PipelineStepDefinition? StepDefinition(PipelineYamlDefinition? definition, PipelineStepRun step)
    {
        var stage = definition?.Stages.FirstOrDefault(candidate => candidate.Name == step.StageName);
        var baseStepName = PipelineRunHelpers.BaseStepName(step);
        return stage?.Steps.FirstOrDefault(candidate => candidate.Name == baseStepName);
    }
}
