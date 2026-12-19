// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Shared.Components.Shared;

namespace Aetheus.Shared.Components.Pipelines;

/// <summary>
/// PLAN-003 (pipelines without an agent lock, 2026-12-11): what a stage needs from the runner that takes it,
/// written in YAML as <c>demands: [shell.posix, docker]</c> on a stage or a job. A stage that declares neither
/// <c>os</c> nor a demand runs on any online pipeline runner; a demand narrows that set to the runners whose
/// reported facts satisfy it. Only names the control plane can check against what an agent reports are accepted,
/// as for <see cref="PipelineCapabilities"/>: a demand nobody checks would read as a guarantee and not be one.
/// </summary>
public static class RunnerDemands
{
    /// <summary>The stage's <c>shell:</c> steps are POSIX scripts and run under bash. Met by every Linux agent
    /// (<c>/bin/bash</c>) and, since L51, by a Windows agent that reports Git for Windows' bash
    /// (<see cref="AgentCapabilities.PosixShell"/>): there the step runs under that bash, not PowerShell. It pins no OS.</summary>
    public const string PosixShell = "shell.posix";

    /// <summary>The runner's <c>shell:</c> steps run under PowerShell (pwsh, else Windows PowerShell): a Windows agent.</summary>
    public const string PowerShell = "shell.powershell";

    /// <summary>The runner reports Docker able to run the platform's Linux images (a Windows engine in
    /// Windows-containers mode is reported unavailable, ADR-065).</summary>
    public const string Docker = "docker";

    public static readonly IReadOnlySet<string> Known =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { PosixShell, PowerShell, Docker };

    /// <summary>The OS family a demand pins, or <see cref="OsType.Unknown"/> when it pins none. Only
    /// <see cref="PowerShell"/> pins one: <see cref="PosixShell"/> is met on Linux and on a Windows agent with Git's bash.</summary>
    public static OsType PinnedOs(string demand) => demand.Trim().ToLowerInvariant() switch
    {
        PowerShell => OsType.Windows,
        _ => OsType.Unknown
    };

    /// <summary>True when the stage's demands include <paramref name="demand"/>.</summary>
    public static bool Contains(IEnumerable<string>? demands, string demand) =>
        demands?.Any(item => string.Equals(item?.Trim(), demand, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>True when the stage's demands include <see cref="PosixShell"/>.</summary>
    public static bool RequiresPosixShell(IEnumerable<string>? demands) => Contains(demands, PosixShell);

    /// <summary>
    /// L51: whether a runner runs a POSIX <c>shell:</c> step under bash. A Linux agent always has (its shell executor
    /// is <c>/bin/bash</c>, also before agents published the capability); any other agent only when its last heartbeat
    /// declared <see cref="AgentCapabilities.PosixShell"/> (Git for Windows' bash found). The one test behind the
    /// placement, the refusal and the dispatch, so the three cannot disagree.
    /// </summary>
    public static bool SatisfiesPosixShell(OsType os, string? capabilitiesJson) =>
        os == OsType.Linux || AgentCapabilities.IsDeclared(capabilitiesJson, AgentCapabilities.PosixShell);

    /// <summary>
    /// The <c>os:</c> token the stage is placed with: its own <c>os</c> when it names one (backward compatible: an
    /// existing <c>os: linux</c> keeps meaning "needs Linux"), else the OS its demands pin, else null (any OS).
    /// <c>os: any</c> is the explicit form of "no OS requirement". Demands pinning two OS families, or one other than
    /// the stage's own <c>os</c>, are a definition error the validator reports; here the stage's <c>os</c> wins.
    /// </summary>
    public static string? EffectiveOs(string? os, IEnumerable<string>? demands)
    {
        if (!string.IsNullOrWhiteSpace(os) && !OsTypeHelper.IsAny(os)) return os;
        var pinned = (demands ?? []).Select(PinnedOs).Where(value => value != OsType.Unknown).Distinct().ToList();
        return pinned.Count == 1 ? OsTypeHelper.ToToken(pinned[0]) : null;
    }

    /// <summary>The definition errors of one stage's or job's demands: an unknown name, both shell families (a stage's
    /// <c>shell:</c> steps run under one shell), an OS family other than the one its <c>os</c> names, or a PowerShell
    /// demand beside an <c>os</c> matrix axis (each leg of that axis is placed on its own OS, which the demand would
    /// contradict on the Linux leg). Empty when the demands are valid.</summary>
    public static IReadOnlyList<string> Validate(string where, string? os, IEnumerable<string>? demands, bool hasOsMatrixAxis = false)
    {
        var list = (demands ?? []).ToList();
        var errors = new List<string>();
        foreach (var demand in list.Where(demand => !Known.Contains(demand?.Trim() ?? string.Empty)))
            errors.Add($"{where}: unknown demand '{demand}' (known: {string.Join(", ", Known.Order(StringComparer.Ordinal))}).");
        if (Contains(list, PosixShell) && Contains(list, PowerShell))
            errors.Add($"{where}: demands '{PosixShell}' and '{PowerShell}' cannot both hold: a stage's shell steps run under one shell.");
        var pinned = list.Select(demand => PinnedOs(demand ?? string.Empty)).Where(value => value != OsType.Unknown).Distinct().ToList();
        var declared = OsTypeHelper.Parse(os);
        if (pinned.Count == 1 && declared != OsType.Unknown && declared != pinned[0])
            errors.Add($"{where}: os '{os}' contradicts the demands, which need a {OsTypeHelper.ToToken(pinned[0])} runner.");
        if (pinned.Count == 1 && hasOsMatrixAxis)
            errors.Add($"{where}: a shell demand pins the {OsTypeHelper.ToToken(pinned[0])} system, so it cannot be combined with an 'os' matrix axis.");
        return errors;
    }
}
