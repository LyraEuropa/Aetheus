// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Agent.Core.Collectors.Zombies;

/// <summary>
/// O-37: samples the zombie processes of a Linux host on every heartbeat so the parent that does not reap them can be
/// found. A process is a zombie when the state of <c>/proc/&lt;pid&gt;/stat</c> is <c>Z</c>; it is reported once the
/// agent has seen it as a zombie for <see cref="ZombieProcessReportDto.MinimumAgeSeconds"/>, a younger one being the
/// normal gap before its parent's <c>wait</c>. The kernel does not record when a process became a zombie, so the age is
/// the time since the first sample that saw it (a lower bound). Read only, with the agent's own rights; a process that
/// vanishes or cannot be read between two reads is skipped. A quiet host logs nothing; a reported zombie is logged once
/// at Information, it is a diagnostic, not an error.
/// </summary>
public sealed class ZombieProcessSampler
{
    private const int MaxCommandLength = 64;
    private const int MaxCgroupLength = 256;

    private readonly string _procRoot;
    private readonly bool _isLinux;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private Dictionary<ZombieKey, DateTime> _firstSeen = [];
    private HashSet<ZombieKey> _logged = [];

    public ZombieProcessSampler(ILogger logger)
        : this("/proc", OperatingSystem.IsLinux(), TimeProvider.System, logger)
    {
    }

    internal ZombieProcessSampler(string procRoot, bool isLinux, TimeProvider timeProvider, ILogger logger)
    {
        _procRoot = procRoot;
        _isLinux = isLinux;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>The zombies unreaped for at least a minute; null on a host without <c>/proc</c> (Windows) or when the
    /// process list cannot be read, which is unknown, never "no zombie".</summary>
    public ZombieProcessReportDto? Sample()
    {
        if (!_isLinux) return null;
        var processIds = ListProcessIds();
        if (processIds is null) return null;

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var minimumAge = TimeSpan.FromSeconds(ZombieProcessReportDto.MinimumAgeSeconds);
        Dictionary<ZombieKey, DateTime> seen = [];
        List<(ZombieKey Key, ProcStat Stat, TimeSpan Age)> old = [];
        foreach (var pid in processIds)
        {
            if (ProcStat.Parse(ReadText(pid, "stat")) is not { State: 'Z' } stat || stat.Pid != pid) continue;
            var key = new ZombieKey(pid, stat.StartTicks);
            var firstSeen = _firstSeen.GetValueOrDefault(key, now);
            seen[key] = firstSeen;
            if (now - firstSeen >= minimumAge) old.Add((key, stat, now - firstSeen));
        }
        // Only the zombies still present are remembered: a reaped one is forgotten, a pid reused later starts afresh.
        _firstSeen = seen;

        var samples = old
            .OrderByDescending(zombie => zombie.Age)
            .ThenBy(zombie => zombie.Key.Pid)
            .Take(ZombieProcessReportDto.MaxSamples)
            .Select(zombie => (zombie.Key, Sample: Describe(zombie.Stat, zombie.Age)))
            .ToList();
        LogNewlyReported(samples);
        return new ZombieProcessReportDto { Count = old.Count, Samples = [.. samples.Select(entry => entry.Sample)] };
    }

    private ZombieProcessSampleDto Describe(ProcStat stat, TimeSpan age) => new()
    {
        Pid = stat.Pid,
        ParentPid = stat.ParentPid,
        Command = Bounded(stat.Command, MaxCommandLength),
        ParentCommand = stat.ParentPid > 0 ? Bounded(ReadText(stat.ParentPid, "comm")?.Trim(), MaxCommandLength) : null,
        Cgroup = Bounded(CgroupPath(ReadText(stat.Pid, "cgroup")), MaxCgroupLength),
        ParentCgroup = stat.ParentPid > 0 ? Bounded(CgroupPath(ReadText(stat.ParentPid, "cgroup")), MaxCgroupLength) : null,
        UnreapedForSeconds = (long)age.TotalSeconds
    };

    private void LogNewlyReported(List<(ZombieKey Key, ZombieProcessSampleDto Sample)> samples)
    {
        foreach (var (key, sample) in samples.Where(entry => !_logged.Contains(entry.Key)))
        {
            _logger.LogInformation(
                "Zombie process {Pid} ({Command}) unreaped for at least {Seconds}s by parent {ParentPid} ({ParentCommand}); cgroup {Cgroup}, parent cgroup {ParentCgroup}",
                sample.Pid, sample.Command, sample.UnreapedForSeconds, sample.ParentPid, sample.ParentCommand,
                sample.Cgroup, sample.ParentCgroup);
        }
        _logged = [.. samples.Select(entry => entry.Key)];
    }

    private List<int>? ListProcessIds()
    {
        try
        {
            return
            [
                .. Directory.EnumerateDirectories(_procRoot)
                    .Select(Path.GetFileName)
                    .Select(name => int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ? pid : 0)
                    .Where(pid => pid > 0)
            ];
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    // A process may exit and vanish between the listing and the read: that is the normal life of /proc, not a failure.
    private string? ReadText(int pid, string file)
    {
        try
        {
            return File.ReadAllText(Path.Combine(_procRoot, pid.ToString(CultureInfo.InvariantCulture), file));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The path of the unified hierarchy (<c>0::/path</c>, cgroup v2); under cgroup v1, the path of the first
    /// hierarchy listed. Null when the file is empty or unreadable.</summary>
    internal static string? CgroupPath(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var paths = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(':', 3))
            .Where(parts => parts.Length == 3 && parts[2].Length > 0)
            .ToList();
        var unified = paths.FirstOrDefault(parts => parts[0] == "0" && parts[1].Length == 0);
        return (unified ?? paths.FirstOrDefault())?[2];
    }

    private static string? Bounded(string? value, int maxLength) =>
        string.IsNullOrEmpty(value) ? null : value.Length <= maxLength ? value : value[..maxLength];

    private readonly record struct ZombieKey(int Pid, long StartTicks);
}
