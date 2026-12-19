// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text.RegularExpressions;

namespace Aetheus.Agent.Core.Services;

/// <summary>
/// The agent's own cgroup v2 on Linux (incident of 2026-11-27): the unit's MemoryMax bounds every step the agent
/// runs, so the admission check measures the room left under it and the step's failure classification reads the
/// cgroup's own out-of-memory kills. The cgroup is the <c>0::&lt;path&gt;</c> line of <c>/proc/self/cgroup</c>,
/// under <c>/sys/fs/cgroup</c>. Every reading is null when its file is missing, unreadable or malformed
/// (cgroup v1, another platform): the callers then fall back to the host-wide reading.
/// </summary>
public sealed class AgentCgroupMemory(Func<string, string[]> readAllLines)
{
    private const string CgroupRoot = "/sys/fs/cgroup";

    /// <summary>The cgroup the agent moves itself into under its delegated unit (<c>TaskProcessScope</c>). Every
    /// reading is the unit's, one level up: the limits are there, and the agent's and its tasks' usage and
    /// out-of-memory kills add up there (<c>memory.current</c> and <c>memory.events</c> are hierarchical).</summary>
    public const string AgentLeaf = "agent";

    /// <summary>The unit's cgroup directory under <c>/sys/fs/cgroup</c>; null when it cannot be read.</summary>
    public string? UnitDirectory() => Directory();

    /// <summary>The reader of the running process's cgroup.</summary>
    public static AgentCgroupMemory Current { get; } = new(File.ReadAllLines);

    /// <summary>The cgroup's <c>memory.max</c> and working set in bytes; the limit is null when it is
    /// <c>max</c> (no limit), the usage null when <c>memory.current</c> cannot be read.</summary>
    public (long? LimitBytes, long? UsageBytes) ReadUsage()
    {
        var directory = Directory();
        if (directory is null)
            return (null, null);

        var limitLine = ReadFirstLine(directory + "/memory.max");
        var limit = limitLine is null || limitLine == "max" ? null : ParseCount(limitLine);
        var current = ReadFirstLine(directory + "/memory.current") is { } currentLine ? ParseCount(currentLine) : null;
        if (current is null)
            return (limit, null);

        // Page cache the kernel can drop without writing anything back is not memory a new step competes with.
        var inactiveFile = ReadKey(directory + "/memory.stat", "inactive_file") ?? 0;
        return (limit, Math.Max(0, current.Value - inactiveFile));
    }

    /// <summary>The <c>oom_kill</c> count of the cgroup's <c>memory.events</c>: processes of the agent's cgroup
    /// (its steps included) the out-of-memory killer ended.</summary>
    public long? ReadOomKills() =>
        Directory() is { } directory ? ReadKey(directory + "/memory.events", "oom_kill") : null;

    /// <summary>The installer's record of the operator's memory-limit overrides.</summary>
    public const string RecordedLimitsFile = "/etc/aetheus-agent-memory-limits";

    private static readonly Regex CgroupValue = new(AgentMemoryLimitsDto.CgroupValuePattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex RecordedValue = new(AgentMemoryLimitsDto.RecordedValuePattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>The cgroup's <c>memory.max</c>, <c>memory.high</c> and <c>memory.swap.max</c> as the kernel writes
    /// them (<c>max</c> or bytes), with the overrides recorded in <paramref name="recordedLimitsFile"/>. Null when
    /// the cgroup cannot be found (Windows, cgroup v1); a single unreadable or malformed value is null on its own.</summary>
    public AgentMemoryLimitsDto? ReadLimits(string recordedLimitsFile = RecordedLimitsFile)
    {
        var path = CgroupPath();
        if (path is null)
            return null;
        var directory = path == "/" ? CgroupRoot : CgroupRoot + path;
        var recorded = ReadLines(recordedLimitsFile) ?? [];
        return new AgentMemoryLimitsDto
        {
            CgroupPath = path.Length <= 500 ? path : null,
            MemoryMax = Matching(ReadFirstLine(directory + "/memory.max"), CgroupValue),
            MemoryHigh = Matching(ReadFirstLine(directory + "/memory.high"), CgroupValue),
            MemorySwapMax = Matching(ReadFirstLine(directory + "/memory.swap.max"), CgroupValue),
            RecordedMemoryMax = Recorded(recorded, "MemoryMax="),
            RecordedMemoryHigh = Recorded(recorded, "MemoryHigh="),
            RecordedMemorySwapMax = Recorded(recorded, "MemorySwapMax=")
        };
    }

    private static string? Recorded(string[] lines, string prefix) =>
        Matching(lines.FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..].Trim(), RecordedValue);

    private static string? Matching(string? value, Regex pattern) =>
        value is not null && pattern.IsMatch(value) ? value : null;

    private string? Directory() =>
        CgroupPath() is { } path ? (path == "/" ? CgroupRoot : CgroupRoot + path) : null;

    private string? CgroupPath()
    {
        var unified = ReadLines("/proc/self/cgroup")?.FirstOrDefault(line => line.StartsWith("0::", StringComparison.Ordinal));
        if (unified is null)
            return null;
        var path = unified[3..].Trim();
        if (!path.StartsWith('/') || path.Contains("..", StringComparison.Ordinal))
            return null;
        // In its own leaf under a delegated unit (<unit>.service/agent), the agent reads the unit's cgroup.
        const string leafSuffix = "/" + AgentLeaf;
        var unit = path.EndsWith(leafSuffix, StringComparison.Ordinal) ? path[..^leafSuffix.Length] : null;
        return unit is not null && unit.EndsWith(".service", StringComparison.Ordinal) ? unit : path;
    }

    private long? ReadKey(string file, string key)
    {
        foreach (var line in ReadLines(file) ?? [])
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[0] == key)
                return ParseCount(parts[1]);
        }
        return null;
    }

    private string? ReadFirstLine(string file) => ReadLines(file) is [var first, ..] ? first.Trim() : null;

    private string[]? ReadLines(string file)
    {
        try
        {
            return readAllLines(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static long? ParseCount(string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : null;
}
