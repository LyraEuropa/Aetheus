// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Shared.Components.Shared;

namespace Aetheus.Shared.Components.Pipelines;

/// <summary>
/// O-34 (user order of 2026-12-13, PLAN-003): every step of every pipeline runs on whichever agent is available, Linux or
/// Windows. A stage that names no OS (or <c>os: any</c>) goes to any online runner that meets its demands; a stage that
/// pins <c>os: linux</c> or <c>os: windows</c> is an exception and says why in <c>os_reason</c>, next to the pin, so every
/// exception is visible where it is made. These rules read a stage (or a job flattened into one) and return the
/// sentence that names what is wrong, or null when nothing is.
/// </summary>
public static class RunnerOsPin
{
    /// <summary>A reason shorter than this says nothing ("linux", "needed"): it names no tool, path or target.</summary>
    public const int MinimumReasonLength = 12;

    /// <summary>True when <paramref name="os"/> binds the stage to one OS family. Absent, <c>any</c>, an unrecognized
    /// token (no constraint, warned separately) and a run parameter (<c>${{ parameters.agentOs }}</c>, chosen by the
    /// run that launches it) bind nothing at definition time.</summary>
    public static bool IsPinned(string? os) =>
        !string.IsNullOrWhiteSpace(os) && !OsTypeHelper.IsParameterExpression(os) && OsTypeHelper.Parse(os) != OsType.Unknown;

    /// <summary>
    /// The pin without a reason: <paramref name="where"/> pins <paramref name="os"/> but its <c>os_reason</c> is missing
    /// or too short to say anything. An <c>os</c> matrix axis is not a pin (each leg runs on its own system on purpose),
    /// so it is never asked for one. Null when the stage pins nothing or says why.
    /// </summary>
    public static string? MissingReason(string where, string? os, string? osReason, bool hasOsMatrixAxis = false)
    {
        if (hasOsMatrixAxis || !IsPinned(os)) return null;
        if ((osReason?.Trim().Length ?? 0) >= MinimumReasonLength) return null;
        return $"{where}: os '{os!.Trim()}' binds it to one system; say why in os_reason (at least {MinimumReasonLength} characters), "
               + "or remove os so any available agent runs it.";
    }

    /// <summary>An <c>os_reason</c> beside no pin explains an exception that does not exist: it is dropped from
    /// sight the day the pin is removed and lies from then on. Null when there is no such orphan.</summary>
    public static string? OrphanReason(string where, string? os, string? osReason) =>
        !string.IsNullOrWhiteSpace(osReason) && !IsPinned(os) && !OsTypeHelper.IsParameterExpression(os)
            ? $"{where}: os_reason is set but the stage pins no OS; remove os_reason, or pin the OS it explains."
            : null;

    /// <summary>
    /// A stage whose <c>shell:</c> steps run on the host and that says neither which shell they are written for
    /// (<c>demands: [shell.posix]</c> or <c>[shell.powershell]</c>) nor which OS it needs: on a Linux runner those
    /// scripts run under bash, on a Windows runner under PowerShell, so once the stage may go to any agent the same
    /// script would be handed to two different shells. A container-isolated stage runs its steps in the container's
    /// shell and is not concerned, nor is a stage sent to one named agent (<c>agent: name</c>): that machine is its
    /// shell. Null when the stage has no host shell step or names its shell, its OS or its machine.
    /// </summary>
    public static string? UnnamedHostShell(string where, PipelineStageDefinition stage)
    {
        if (stage.Isolation?.IsContainer == true) return null;
        if (!string.IsNullOrWhiteSpace(stage.Agent) && !stage.Agent.Trim().Equals("default", StringComparison.OrdinalIgnoreCase))
            return null;
        if (!stage.Steps.Any(step => !string.IsNullOrWhiteSpace(step.Shell))) return null;
        if (IsPinned(stage.Os) || OsTypeHelper.IsParameterExpression(stage.Os)) return null;
        if (stage.Matrix?.ContainsKey("os") == true) return null;
        if (RunnerDemands.Contains(stage.Demands, RunnerDemands.PosixShell)
            || RunnerDemands.Contains(stage.Demands, RunnerDemands.PowerShell)) return null;
        return $"{where}: its shell steps name no shell; a Linux agent runs them under bash and a Windows agent under "
               + $"PowerShell. Declare demands: [{RunnerDemands.PosixShell}] (bash, Linux or Git for Windows) or "
               + $"[{RunnerDemands.PowerShell}].";
    }

    /// <summary>Every O-34 finding of the stages of a flattened definition (one stage per job), in stage order.</summary>
    public static IReadOnlyList<string> Findings(IEnumerable<PipelineStageDefinition> stages)
    {
        var findings = new List<string>();
        foreach (var stage in stages)
        {
            var where = $"Stage '{stage.Name}'";
            var hasOsAxis = stage.Matrix?.ContainsKey("os") == true;
            if (MissingReason(where, stage.Os, stage.OsReason, hasOsAxis) is { } missing) findings.Add(missing);
            if (OrphanReason(where, stage.Os, stage.OsReason) is { } orphan) findings.Add(orphan);
            if (UnnamedHostShell(where, stage) is { } shell) findings.Add(shell);
        }
        return findings;
    }
}
