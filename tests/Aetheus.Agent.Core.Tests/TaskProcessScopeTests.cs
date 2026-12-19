// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using Aetheus.Agent.Core.Executors;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Agent.Core.Tests;

// Incident of 2026-11-29: a CI compile in the agent's own cgroup throttled the agent's heartbeat and polling. Each
// step now runs in its own cgroup of the unit's delegated subtree. The directory trees below stand for that subtree:
// the kernel's own rules (a write moving a process, the files a new cgroup gets) are proved on a systemd host.
public sealed class TaskProcessScopeTests : IDisposable
{
    private const int AgentPid = 4242;
    private readonly string _root = Directory.CreateTempSubdirectory("aetheus-unit-cgroup-").FullName;
    private readonly string _unit;

    public TaskProcessScopeTests() =>
        _unit = Directory.CreateDirectory(Path.Combine(_root, "aetheus-agent.service")).FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Wrap_CarriesTheProgramAndItsArgumentsUnchangedBehindTheShellThatJoinsTheTaskCgroup()
    {
        var startInfo = Bash("umask 0077\necho 'a b'");
        startInfo.WorkingDirectory = "/var/lib/aetheus-agent";
        startInfo.Environment["STEP_SECRET"] = "s3cr3t";
        const string procs = "/sys/fs/cgroup/system.slice/aetheus-agent.service/task-0123/cgroup.procs";

        TaskProcessScope.Wrap(startInfo, procs);

        Assert.Equal("/bin/sh", startInfo.FileName);
        Assert.Equal(
            ["-c", TaskProcessScope.JoinScript, "aetheus-task", procs, "/bin/bash", "-c", "umask 0077\necho 'a b'"],
            startInfo.ArgumentList);
        // The shell writes its own PID, then execs the step: same process, environment, directory and streams.
        Assert.StartsWith("{ echo $$ > \"$1\"; }", TaskProcessScope.JoinScript, StringComparison.Ordinal);
        Assert.EndsWith("shift\nexec \"$@\"", TaskProcessScope.JoinScript, StringComparison.Ordinal);
        Assert.Equal("/var/lib/aetheus-agent", startInfo.WorkingDirectory);
        Assert.Equal("s3cr3t", startInfo.Environment["STEP_SECRET"]);
        Assert.True(startInfo.RedirectStandardOutput);
        Assert.True(startInfo.RedirectStandardError);
    }

    [Theory]
    [InlineData("6400M", null, 6400L * 1024 * 1024)]
    [InlineData("4G", null, 4L * 1024 * 1024 * 1024)]
    [InlineData("512K", null, 512L * 1024)]
    [InlineData("1T", null, 1L << 40)]
    [InlineData("123456789", null, 123456789L)]
    [InlineData("40%", 16_000_000_000L, 6_400_000_000L)]
    [InlineData("40%", null, null)]
    [InlineData("infinity", null, null)]
    [InlineData("", null, null)]
    [InlineData(null, null, null)]
    [InlineData("0", null, null)]
    [InlineData("6.4G", null, null)]
    [InlineData("101%", 16_000_000_000L, null)]
    public void ParseMemoryHigh_ReadsTheSystemdSizeTheInstallerWrote(string? value, long? physical, long? expected) =>
        Assert.Equal(expected, TaskProcessScope.ParseMemoryHigh(value, physical));

    [Theory]
    [InlineData(false, "/sys/fs/cgroup/system.slice/aetheus-agent.service", "not Linux")]
    [InlineData(true, null, "cgroup v2 could not be read")]
    [InlineData(true, "/sys/fs/cgroup", "does not run as a systemd service")]
    [InlineData(true, "/sys/fs/cgroup/user.slice/user-1000.slice/session-3.scope", "does not run as a systemd service")]
    public void Decide_HostWithoutCgroupV2_FallsBackWithoutTouchingAnything(bool isLinux, string? unit, string expectedReason)
    {
        var availability = TaskProcessScope.Decide(isLinux, unit, 1024, AgentPid);

        Assert.Null(availability.Tree);
        Assert.Contains(expectedReason, availability.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Decide_DelegatedUnit_MovesTheAgentIntoItsLeaf_AndEnablesTheMemoryControllerForTheTasks()
    {
        DelegatedUnit(processes: $"{AgentPid}\n");

        var availability = TaskProcessScope.Decide(true, _unit, null, AgentPid);

        Assert.Null(availability.Reason);
        Assert.Equal(_unit, availability.Tree?.UnitDirectory);
        Assert.Equal(AgentPid.ToString(System.Globalization.CultureInfo.InvariantCulture), File.ReadAllText(Path.Combine(_unit, "agent", "cgroup.procs")));
        Assert.Equal("+memory", File.ReadAllText(Path.Combine(_unit, "cgroup.subtree_control")));
        // The probe's task cgroup is removed once it proved it can be created.
        Assert.Empty(Directory.EnumerateDirectories(_unit, TaskProcessScope.TaskLeafPrefix + "*"));
    }

    [Fact]
    public void Decide_UnitNotDelegated_FallsBackWithTheKernelsRefusal()
    {
        // No cgroup.subtree_control the agent may write: an old unit without Delegate=memory.
        Directory.CreateDirectory(Path.Combine(_unit, "agent"));
        File.WriteAllText(Path.Combine(_unit, "agent", "cgroup.procs"), string.Empty);
        File.WriteAllText(Path.Combine(_unit, "cgroup.procs"), $"{AgentPid}\n");

        var availability = TaskProcessScope.Decide(true, _unit, null, AgentPid);

        Assert.Null(availability.Tree);
        Assert.Contains("is not delegated to it (Delegate=memory", availability.Reason, StringComparison.Ordinal);
        Assert.Contains("cgroup.subtree_control", availability.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Decide_TaskCgroupWithoutMemoryHigh_FallsBack()
    {
        // The memory controller is not enabled for the unit's children: a new cgroup has no memory.high.
        DelegatedUnit(processes: $"{AgentPid}\n");

        var availability = TaskProcessScope.Decide(true, _unit, 6L << 30, AgentPid);

        Assert.Null(availability.Tree);
        Assert.Contains("memory.high", availability.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void TryWrap_Unavailable_LeavesTheStartUntouched_LogsOnce_AndReportsTheReason()
    {
        var logger = new RecordingLogger();
        var scope = new TaskProcessScope(() => TaskScopeAvailability.Unavailable("the host is not Linux"), logger);
        var first = Bash("echo one");
        var second = Bash("echo two");

        Assert.False(scope.TryWrap(first));
        Assert.False(scope.TryWrap(second));
        Assert.False(scope.IsActive);

        Assert.Equal("/bin/bash", first.FileName);
        Assert.Equal(["-c", "echo one"], first.ArgumentList);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("the host is not Linux", entry.Message, StringComparison.Ordinal);
        Assert.Equal<(bool, string?, string?)>((false, null, "the host is not Linux"), scope.Report());
    }

    [Fact]
    public void TryWrap_Active_StartsEachStepInItsOwnNewTaskCgroup()
    {
        DelegatedUnit(processes: string.Empty);
        var logger = new RecordingLogger();
        var scope = new TaskProcessScope(() => new TaskScopeAvailability(new DelegatedCgroupTree(_unit), 6L << 30, null), logger);
        var first = Bash("echo one");
        var second = Bash("echo two");

        Assert.False(scope.TryWrap(first), "Without memory.high in the new cgroup, the step stays in the agent's.");
        Assert.Equal("/bin/bash", first.FileName);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("memory.high", StringComparison.Ordinal));

        var unbounded = new TaskProcessScope(() => new TaskScopeAvailability(new DelegatedCgroupTree(_unit), null, null), NullLogger.Instance);
        Assert.True(unbounded.TryWrap(first));
        Assert.True(unbounded.TryWrap(second));

        Assert.True(unbounded.IsActive);
        Assert.Equal<(bool, string?, string?)>((true, "max", null), unbounded.Report());
        var firstProcs = first.ArgumentList[3];
        var secondProcs = second.ArgumentList[3];
        Assert.NotEqual(firstProcs, secondProcs);
        foreach (var procs in new[] { firstProcs, secondProcs })
        {
            var leaf = Path.GetDirectoryName(procs)!;
            Assert.Equal(_unit, Path.GetDirectoryName(leaf));
            Assert.StartsWith(TaskProcessScope.TaskLeafPrefix, Path.GetFileName(leaf), StringComparison.Ordinal);
            Assert.True(Directory.Exists(leaf));
        }
    }

    [Fact]
    public void TryWrap_ArgumentsAsOneString_IsLeftAsItIs()
    {
        var scope = new TaskProcessScope(
            () => new TaskScopeAvailability(new DelegatedCgroupTree(_unit), null, null), NullLogger.Instance);
        var startInfo = new ProcessStartInfo("/usr/bin/docker", "ps -a");

        Assert.False(scope.TryWrap(startInfo));

        Assert.Equal("/usr/bin/docker", startInfo.FileName);
        Assert.Equal("ps -a", startInfo.Arguments);
        Assert.Empty(Directory.EnumerateDirectories(_unit));
    }

    // The files a delegated unit cgroup holds for the agent: its process list and subtree_control, and the agent's
    // own leaf once created (the kernel creates a cgroup's files with it).
    private void DelegatedUnit(string processes)
    {
        File.WriteAllText(Path.Combine(_unit, "cgroup.procs"), processes);
        File.WriteAllText(Path.Combine(_unit, "cgroup.subtree_control"), string.Empty);
        Directory.CreateDirectory(Path.Combine(_unit, "agent"));
        File.WriteAllText(Path.Combine(_unit, "agent", "cgroup.procs"), string.Empty);
    }

    private static ProcessStartInfo Bash(string command)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "/bin/bash",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(command);
        return startInfo;
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
