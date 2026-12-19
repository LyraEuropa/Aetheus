// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Shared.Components.Servers;

/// <summary>
/// O-37: the zombie processes (state <c>Z</c>) of a Linux host that stayed unreaped for at least
/// <see cref="MinimumAgeSeconds"/>, sampled by the agent on every heartbeat so their parent can be found. A diagnostic,
/// never an alert. Sent by Linux agents only; a heartbeat without it (Windows, an older agent, an unreadable
/// <c>/proc</c>) is unknown, never "no zombie".
/// </summary>
public sealed record ZombieProcessReportDto
{
    /// <summary>Most zombies the agent describes; <see cref="Count"/> still counts every one.</summary>
    public const int MaxSamples = 16;

    /// <summary>A zombie younger than this is the normal gap before its parent reaps it and is not reported.</summary>
    public const int MinimumAgeSeconds = 60;

    /// <summary>Zombies observed unreaped for at least <see cref="MinimumAgeSeconds"/>, all of them.</summary>
    [Range(0, int.MaxValue)]
    public int Count { get; init; }

    /// <summary>The oldest of them, at most <see cref="MaxSamples"/>.</summary>
    [MaxLength(MaxSamples)]
    public List<ZombieProcessSampleDto> Samples { get; init; } = [];
}

/// <summary>One zombie process with the parent that does not reap it.</summary>
public sealed record ZombieProcessSampleDto
{
    [Range(1, int.MaxValue)]
    public int Pid { get; init; }

    /// <summary>The parent process, the one that must reap the zombie (<c>ppid</c> of <c>/proc/&lt;pid&gt;/stat</c>).</summary>
    [Range(0, int.MaxValue)]
    public int ParentPid { get; init; }

    /// <summary>The zombie's command name (<c>comm</c>, 15 characters in the kernel).</summary>
    [StringLength(64)]
    public string? Command { get; init; }

    /// <summary>The parent's command name; null when the parent could not be read.</summary>
    [StringLength(64)]
    public string? ParentCommand { get; init; }

    /// <summary>The zombie's cgroup (<c>/proc/&lt;pid&gt;/cgroup</c>): a docker scope, the agent's task cgroup or a
    /// system unit tell who spawned it. Null when unreadable.</summary>
    [StringLength(256)]
    public string? Cgroup { get; init; }

    /// <summary>The parent's cgroup; null when unreadable.</summary>
    [StringLength(256)]
    public string? ParentCgroup { get; init; }

    /// <summary>How long the agent has seen this process as a zombie, in seconds: a lower bound, the process may have
    /// died up to one heartbeat before the first sample that saw it.</summary>
    [Range(0, long.MaxValue)]
    public long UnreapedForSeconds { get; init; }
}

/// <summary>
/// What the server page shows of the zombies of a host: the last report, and the last one that held any, since a
/// zombie that lasts a few minutes is gone before anyone looks (O-37).
/// </summary>
public sealed record ZombieProcessStatusDto
{
    /// <summary>The report of the last heartbeat that carried one.</summary>
    public ZombieProcessReportDto Latest { get; init; } = new();

    /// <summary>The last report that held at least one zombie; null while none was ever reported.</summary>
    public ZombieProcessReportDto? LastSeen { get; init; }

    /// <summary>When <see cref="LastSeen"/> was received (UTC).</summary>
    public DateTime? LastSeenAtUtc { get; init; }
}
