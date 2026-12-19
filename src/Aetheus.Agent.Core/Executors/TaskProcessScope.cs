// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Globalization;

namespace Aetheus.Agent.Core.Executors;

/// <summary>
/// Incident of 2026-11-29: a CI compile ran inside the agent's own cgroup (aetheus-agent.service), the cgroup's
/// MemoryHigh throttled every thread of it, the agent's heartbeat and polling included, and the server showed the
/// host Offline for two hours. On Linux a task's process tree therefore runs in its own cgroup, a sibling of the
/// agent's, with its own <c>memory.high</c>: the kernel throttles the task and never the agent.
/// <para>
/// The cgroup subtree of the unit is delegated to the agent (<c>Delegate=memory</c> in aetheus-agent.service, written
/// by install-agent-linux.sh; user decision of 2026-12-01: never sudoers, and polkit only if its rule can be bounded,
/// which it cannot, see docs/contracts/deployment.md). Once, on first use, the agent moves itself into
/// <c>&lt;unit&gt;/agent</c> and enables the memory controller for the unit's children; each step then starts
/// through <c>/bin/sh</c>, which writes its own PID into a new <c>&lt;unit&gt;/task-&lt;id&gt;</c> cgroup and execs
/// the step unchanged (same PID, environment, working directory, standard streams and exit code), so a timeout or
/// a cancellation still kills its tree. The unit's own <c>MemoryMax</c> and <c>MemorySwapMax</c> still bound the
/// agent and every task together.
/// </para>
/// <para>
/// Without delegation (an old unit, cgroup v1, a container, Windows) every task runs in the agent's cgroup as
/// before; the reason is logged once at Information and reported by the heartbeat (server page, agent
/// configuration card), never silent.
/// </para>
/// </summary>
public sealed class TaskProcessScope
{
    /// <summary>The cgroup the agent moves itself into, under its unit's.</summary>
    public const string AgentLeaf = AgentCgroupMemory.AgentLeaf;

    /// <summary>The prefix of every task cgroup's name, under the unit's.</summary>
    public const string TaskLeafPrefix = DelegatedCgroupTree.TaskLeafPrefix;

    /// <summary>The unit's environment variable carrying the <c>memory.high</c> of each task cgroup, as the installer
    /// wrote it (a systemd size: bytes, K/M/G/T, a percentage of the physical memory, or <c>infinity</c>).</summary>
    public const string TaskMemoryHighVariable = "AETHEUS_TASK_MEMORY_HIGH";

    // The step's shell writes its own PID into the task cgroup, then becomes the step. A refused write leaves the step
    // in the agent's cgroup, said in the step's own log.
    internal const string JoinScript =
        "{ echo $$ > \"$1\"; } 2>/dev/null || echo \"aetheus-agent: this step could not join its own cgroup ($1) and runs in the agent's\" >&2\nshift\nexec \"$@\"";

    private const string Shell = "/bin/sh";

    private readonly Lazy<TaskScopeAvailability> _availability;
    private readonly ILogger _logger;

    public TaskProcessScope(ILogger<TaskProcessScope> logger)
        : this(ProbeHost, logger)
    {
    }

    internal TaskProcessScope(Func<TaskScopeAvailability> probe, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _availability = new Lazy<TaskScopeAvailability>(() =>
        {
            var availability = probe();
            if (availability.Tree is { } tree)
                logger.LogInformation(
                    "Task processes run in their own cgroup under {Unit} (memory.high {MemoryHigh}), outside the agent's",
                    tree.UnitDirectory,
                    availability.MemoryHigh?.ToString(CultureInfo.InvariantCulture) ?? "max");
            else
                logger.LogInformation(
                    "Task processes run in the agent's own cgroup: {Reason}",
                    availability.Reason);
            return availability;
        }, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Whether task processes are started in their own cgroup (probed on first use).</summary>
    public bool IsActive => _availability.Value.Tree is not null;

    /// <summary>What the heartbeat reports: whether steps run in their own cgroup, the <c>memory.high</c> each one
    /// gets (bytes, or <c>max</c>), and otherwise why not.</summary>
    public (bool Isolated, string? MemoryHigh, string? Reason) Report()
    {
        var availability = _availability.Value;
        return availability.Tree is null
            ? (false, null, availability.Reason)
            : (true, availability.MemoryHigh?.ToString(CultureInfo.InvariantCulture) ?? "max", null);
    }

    /// <summary>Rewrites <paramref name="startInfo"/> so its process starts in a new task cgroup. Returns false, and
    /// leaves it untouched, when isolation is unavailable, the task cgroup cannot be created, or the start passes its
    /// arguments as one string (only an argument list can be carried through unchanged).</summary>
    public bool TryWrap(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        var availability = _availability.Value;
        if (availability.Tree is not { } tree || !string.IsNullOrEmpty(startInfo.Arguments))
            return false;

        string procsFile;
        try
        {
            procsFile = tree.CreateTaskLeaf(TaskLeafPrefix + Guid.NewGuid().ToString("N"), availability.MemoryHigh);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(
                "A task cgroup could not be created under {Unit}; this step runs in the agent's cgroup: {Error}",
                tree.UnitDirectory,
                ex.Message);
            return false;
        }
        Wrap(startInfo, procsFile);
        return true;
    }

    /// <summary>The command construction: <c>/bin/sh -c JoinScript</c>, the task cgroup's <c>cgroup.procs</c>, then
    /// the original program with its arguments, unchanged.</summary>
    internal static void Wrap(ProcessStartInfo startInfo, string procsFile)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        ArgumentException.ThrowIfNullOrEmpty(procsFile);
        var program = startInfo.FileName;
        var arguments = startInfo.ArgumentList.ToList();

        startInfo.FileName = Shell;
        startInfo.ArgumentList.Clear();
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(JoinScript);
        startInfo.ArgumentList.Add("aetheus-task");
        startInfo.ArgumentList.Add(procsFile);
        startInfo.ArgumentList.Add(program);
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
    }

    /// <summary>Decides from the host's facts whether task cgroups can be created, and proves it on the real tree:
    /// the agent moves itself into <see cref="AgentLeaf"/>, enables the memory controller for the unit's children,
    /// and creates (then removes) a probe task cgroup with its <c>memory.high</c>.</summary>
    internal static TaskScopeAvailability Decide(bool isLinux, string? unitDirectory, long? memoryHigh, int ownProcessId)
    {
        if (!isLinux)
            return TaskScopeAvailability.Unavailable("the host is not Linux");
        if (unitDirectory is null)
            return TaskScopeAvailability.Unavailable("the agent's cgroup v2 could not be read (cgroup v1, or no /proc/self/cgroup)");
        // Only a systemd service's own cgroup is ever reorganized, never a container's or a session's.
        if (!unitDirectory.EndsWith(".service", StringComparison.Ordinal))
            return TaskScopeAvailability.Unavailable("the agent does not run as a systemd service (its cgroup is " + unitDirectory + ")");

        var tree = new DelegatedCgroupTree(unitDirectory);
        try
        {
            tree.Prepare(ownProcessId);
            var probe = tree.CreateTaskLeaf(TaskLeafPrefix + "probe-" + Guid.NewGuid().ToString("N"), memoryHigh);
            _ = DelegatedCgroupTree.TryRemove(Path.GetDirectoryName(probe)!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return TaskScopeAvailability.Unavailable(
                "the agent's cgroup " + unitDirectory + " is not delegated to it (Delegate=memory and its ReadWritePaths in "
                + "aetheus-agent.service, written by install-agent-linux.sh): " + ex.Message);
        }
        return new TaskScopeAvailability(tree, memoryHigh, null);
    }

    /// <summary>The <c>memory.high</c> in bytes for a systemd size from the unit (<see cref="TaskMemoryHighVariable"/>):
    /// a byte count or K, M, G, T (powers of 1024), a percentage of <paramref name="physicalMemoryBytes"/>; null for
    /// <c>infinity</c>, nothing, an unknown shape, or a percentage without the physical memory.</summary>
    internal static long? ParseMemoryHigh(string? value, long? physicalMemoryBytes)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        value = value.Trim();
        if (value.EndsWith('%'))
            return int.TryParse(value[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var percent)
                   && percent is >= 1 and <= 100 && physicalMemoryBytes is > 0
                ? physicalMemoryBytes.Value / 100 * percent
                : null;
        var multiplier = value[^1] switch
        {
            'K' => 1L << 10,
            'M' => 1L << 20,
            'G' => 1L << 30,
            'T' => 1L << 40,
            _ => 1L
        };
        var digits = multiplier == 1 ? value : value[..^1];
        return long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
               && count is > 0 and <= (1L << 40)
            ? count * multiplier
            : null;
    }

    private static TaskScopeAvailability ProbeHost() =>
        Decide(
            OperatingSystem.IsLinux(),
            AgentCgroupMemory.Current.UnitDirectory(),
            ParseMemoryHigh(Environment.GetEnvironmentVariable(TaskMemoryHighVariable), PhysicalMemoryBytes()),
            Environment.ProcessId);

    private static long? PhysicalMemoryBytes()
    {
        try
        {
            var line = File.ReadLines("/proc/meminfo").FirstOrDefault(l => l.StartsWith("MemTotal:", StringComparison.Ordinal));
            var parts = line?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts is [_, var kib, "kB"] && long.TryParse(kib, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                ? value * 1024
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>The unit's cgroup subtree the agent was delegated: the agent in <see cref="AgentCgroupMemory.AgentLeaf"/>,
/// each task in its own <see cref="TaskLeafPrefix"/> cgroup beside it. Every failure is an
/// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> for the caller to report.</summary>
internal sealed class DelegatedCgroupTree(string unitDirectory)
{
    /// <summary>The prefix of every task cgroup's name.</summary>
    public const string TaskLeafPrefix = "task-";

    public string UnitDirectory { get; } = unitDirectory;

    /// <summary>Moves the agent, then every other process still in the unit's own cgroup, into the agent's, and
    /// enables the memory controller for the unit's children (the kernel refuses it while a process is left in the
    /// unit's own cgroup).</summary>
    public void Prepare(int ownProcessId)
    {
        var agentProcs = Path.Combine(UnitDirectory, AgentCgroupMemory.AgentLeaf, "cgroup.procs");
        Directory.CreateDirectory(Path.GetDirectoryName(agentProcs)!);
        // The agent first: a refusal here is the answer.
        Write(agentProcs, ownProcessId.ToString(CultureInfo.InvariantCulture));
        // A short-lived child that ended since the list was read cannot be moved (ESRCH); one that is still there
        // makes the subtree_control write below fail, and is named in the reason.
        var unmoved = new List<string>();
        foreach (var pid in File.ReadAllLines(Path.Combine(UnitDirectory, "cgroup.procs")))
        {
            if (pid.Length == 0 || pid == ownProcessId.ToString(CultureInfo.InvariantCulture))
                continue;
            try
            {
                Write(agentProcs, pid);
            }
            catch (IOException)
            {
                unmoved.Add(pid);
            }
        }
        try
        {
            Write(Path.Combine(UnitDirectory, "cgroup.subtree_control"), "+memory");
        }
        catch (IOException ex) when (unmoved.Count > 0)
        {
            throw new IOException(
                "process(es) " + string.Join(", ", unmoved) + " could not leave the unit's own cgroup: " + ex.Message, ex);
        }
    }

    /// <summary>Creates the task cgroup <paramref name="name"/> with its <c>memory.high</c> and returns its
    /// <c>cgroup.procs</c>. Task cgroups whose processes all ended are removed first.</summary>
    public string CreateTaskLeaf(string name, long? memoryHigh)
    {
        RemoveEndedTaskLeaves();
        var leaf = Path.Combine(UnitDirectory, name);
        Directory.CreateDirectory(leaf);
        if (memoryHigh is { } high)
            Write(Path.Combine(leaf, "memory.high"), high.ToString(CultureInfo.InvariantCulture));
        return Path.Combine(leaf, "cgroup.procs");
    }

    private void RemoveEndedTaskLeaves()
    {
        foreach (var leaf in Directory.EnumerateDirectories(UnitDirectory, TaskLeafPrefix + "*"))
        {
            var events = Path.Combine(leaf, "cgroup.events");
            if (File.Exists(events) && File.ReadLines(events).Contains("populated 0"))
                _ = TryRemove(leaf);
        }
    }

    /// <summary>Removes an empty cgroup (rmdir). False when it is busy (a process joined it since) or already gone:
    /// the next sweep tries again.</summary>
    public static bool TryRemove(string leaf)
    {
        try
        {
            Directory.Delete(leaf);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    // One write per value: the cgroup files take one value per write(2).
    private static void Write(string file, string value)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        var bytes = System.Text.Encoding.ASCII.GetBytes(value);
        stream.Write(bytes);
        stream.Flush();
    }
}

/// <summary>The probe's verdict: the delegated tree and each task's <c>memory.high</c> when isolation works, else the
/// reason it does not.</summary>
internal sealed record TaskScopeAvailability(DelegatedCgroupTree? Tree, long? MemoryHigh, string? Reason)
{
    public static TaskScopeAvailability Unavailable(string reason) => new(null, null, reason);
}
