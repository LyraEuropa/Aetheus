// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;
using System.Diagnostics;
using Aetheus.Agent.Core.Executors;
using Aetheus.Agent.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Agent.Core.Tests;

[Collection(ProcessSpawningTestCollection.Name)]
public sealed class ExecutorProcessRunnerTests
{
    [Fact]
    public async Task RunAsync_Success_PublishesResourceMetrics()
    {
        var health = new AgentRuntimeHealth(TimeProvider.System);
        var runner = new ExecutorProcessRunner(
            health,
            NullLogger<ExecutorProcessRunner>.Instance);
        var output = new ConcurrentQueue<string>();

        var result = await runner.RunAsync(
            BuildSuccessfulCommand(),
            timeoutSeconds: 10,
            (line, _) =>
            {
                output.Enqueue(line);
                return Task.CompletedTask;
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Contains(output, line => line.StartsWith(
            "##aetheus[pipelinemetric key=step.cpu;type=Duration;unit=s]",
            StringComparison.Ordinal));
        Assert.Equal(0, health.ActiveProcessCount);
        Assert.True(health.IsIdle);
    }

    // R-36: the real lines of docker compose, jscpd and trivy arrive on a real stderr pipe; only the line that
    // states an error is an Error, the others stay visible without being red, and none is lost.
    [Fact]
    public async Task RunAsync_ToolProgressOnStderr_IsNotLoggedAsAnError()
    {
        var runner = new ExecutorProcessRunner(
            new AgentRuntimeHealth(TimeProvider.System),
            NullLogger<ExecutorProcessRunner>.Instance);
        var output = new ConcurrentQueue<(string Line, TaskLogLevel Level)>();

        var result = await runner.RunAsync(
            BuildStderrCommand(),
            timeoutSeconds: 10,
            (line, level) =>
            {
                output.Enqueue((line, level));
                return Task.CompletedTask;
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        var levels = output
            .GroupBy(entry => entry.Line.Trim())
            .ToDictionary(group => group.Key, group => group.First().Level);
        // Task 50105: docker compose progress is information (it used to be a warning).
        Assert.Equal(TaskLogLevel.Info, levels["[stderr] Volume aetheus-qa-rollback-2848-x Creating"]);
        Assert.Equal(TaskLogLevel.Warning, levels["[stderr] Using config from .jscpd.json"]);
        Assert.Equal(TaskLogLevel.Info, levels["[stderr] INFO Detected OS family=ubuntu"]);
        Assert.Equal(TaskLogLevel.Error, levels["ERROR the scan failed"]);
    }

    [Fact]
    public async Task RunAsync_ExternalCancellation_TerminatesAndWaitsForDescendantTree()
    {
        var startedMarker = Path.Combine(Path.GetTempPath(), $"aetheus-started-{Guid.NewGuid():N}.marker");
        var health = new AgentRuntimeHealth(TimeProvider.System);
        var runner = new ExecutorProcessRunner(
            health,
            NullLogger<ExecutorProcessRunner>.Instance);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        var descendantId = 0;

        try
        {
            var execution = runner.RunAsync(
                BuildDescendantCommand(startedMarker),
                timeoutSeconds: RunnerTimeoutSeconds,
                static (_, _) => Task.CompletedTask,
                cancellation.Token);

            // The descendant announces itself with its process id: cancelling before it exists would cancel a
            // bare root and prove nothing about the tree. PowerShell takes 3.6 to 7.1 s to start on a loaded
            // machine, and the descendant lives for minutes, so a stall of the test thread (measured at over
            // 3 s under load) cannot let it finish by itself before the cancellation.
            var startupWait = Stopwatch.StartNew();
            while (!TryReadProcessId(startedMarker, out descendantId)
                && !execution.IsCompleted
                && startupWait.Elapsed < TimeSpan.FromSeconds(60))
                await Task.Delay(TimeSpan.FromMilliseconds(25), TestContext.Current.CancellationToken);
            var startedAfter = startupWait.ElapsedMilliseconds;
            Assert.True(descendantId > 0, $"The descendant did not announce itself {startedAfter} ms after the start.");
            Assert.False(execution.IsCompleted, "The descendant command exited before cancellation.");
            var countedAtStart = health.ActiveProcessCount;
            Assert.True(countedAtStart == 1,
                $"Expected the root command alone to be counted {startedAfter} ms after the start, got "
                + $"{countedAtStart}: " + string.Join(" | ", health.DescribeActiveProcesses()));
            Assert.False(health.IsIdle);

            await cancellation.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);

            // A360-38: this asserted an exact 0 the instant the task faulted, and failed intermittently
            // under load with a non-zero count. The production side is not wrong: ActiveProcessCount asks
            // the OS, and IsRunning deliberately answers "still running" on a Win32Exception, because
            // claiming idle while processes survive is the dangerous direction for a health signal that
            // gates accepting work. Reaping a descendant TREE is asynchronous by nature, so the contract
            // is "converges to zero", not "is zero on this exact instruction". The wait is bounded, so a
            // tree that genuinely survives still fails the test - it just fails on the real defect.
            var settle = Stopwatch.StartNew();
            while (health.ActiveProcessCount > 0 && settle.Elapsed < TimeSpan.FromSeconds(10))
                await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);

            Assert.True(health.ActiveProcessCount == 0,
                $"Still counted {settle.ElapsedMilliseconds} ms after cancellation: "
                + string.Join(" | ", health.DescribeActiveProcesses()));
            Assert.True(health.IsIdle);

            // The survivor is looked up by its id: it was seen only by a marker it wrote 3 s after its
            // start, a timed witness that a stalled test thread read too early or too late.
            var survivor = Stopwatch.StartNew();
            while (IsRunning(descendantId) && survivor.Elapsed < TimeSpan.FromSeconds(10))
                await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);
            Assert.False(
                IsRunning(descendantId),
                $"The descendant (PID {descendantId}) survived external cancellation: still running {survivor.ElapsedMilliseconds} ms "
                + $"after the settle (it was seen running {startedAfter} ms after the start, {countedAtStart} process(es) counted then).");
        }
        finally
        {
            File.Delete(startedMarker);
        }
    }

    // Incident of 2026-11-29: the liveness watchdog ends a running task tree that starves the agent; the run then
    // fails with the watchdog's reason instead of running on or reporting a timeout.
    [Fact]
    public async Task RunAsync_TaskTreeAbort_KillsTheTreeAndFailsWithTheReason()
    {
        const string Reason = "Aetheus agent self-repair: heartbeat stalled; the task's process tree was killed";
        var startedMarker = Path.Combine(Path.GetTempPath(), $"aetheus-started-{Guid.NewGuid():N}.marker");
        var health = new AgentRuntimeHealth(TimeProvider.System);
        var runner = new ExecutorProcessRunner(health, NullLogger<ExecutorProcessRunner>.Instance);
        try
        {
            var execution = runner.RunAsync(
                BuildDescendantCommand(startedMarker),
                timeoutSeconds: RunnerTimeoutSeconds,
                static (_, _) => Task.CompletedTask,
                TestContext.Current.CancellationToken);

            var descendantId = 0;
            var startupWait = Stopwatch.StartNew();
            while (!TryReadProcessId(startedMarker, out descendantId)
                && !execution.IsCompleted
                && startupWait.Elapsed < TimeSpan.FromSeconds(60))
                await Task.Delay(TimeSpan.FromMilliseconds(25), TestContext.Current.CancellationToken);
            Assert.True(descendantId > 0, "The descendant did not announce itself.");
            Assert.True(health.HasAbortableTaskTrees, "The running tree was not registered for the watchdog.");

            Assert.Equal(1, health.AbortTaskTrees(Reason));

            var result = await execution.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            Assert.False(result.TimedOut);
            Assert.NotEqual(0, result.ExitCode);
            Assert.Equal(Reason, result.FailureReason);
            Assert.False(health.HasAbortableTaskTrees);

            var survivor = Stopwatch.StartNew();
            while (IsRunning(descendantId) && survivor.Elapsed < TimeSpan.FromSeconds(10))
                await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);
            Assert.False(IsRunning(descendantId), $"The descendant (PID {descendantId}) survived the abort.");
        }
        finally
        {
            File.Delete(startedMarker);
        }
    }

    // Run 4074 (2026-11-25): a step with a 1800 s timeout lived 8 467 s. A silent step whose shell waits on a grandchild
    // that keeps both output pipes open must still end at its deadline: the whole tree killed, the step reported
    // Timeout, within a bounded grace.
    [Fact]
    public async Task RunAsync_SilentTreePastItsTimeout_IsKilledWholeAndReportedTimeout()
    {
        const int TimeoutSeconds = 2;
        var startedMarker = Path.Combine(Path.GetTempPath(), $"aetheus-started-{Guid.NewGuid():N}.marker");
        var health = new AgentRuntimeHealth(TimeProvider.System);
        var runner = new ExecutorProcessRunner(health, NullLogger<ExecutorProcessRunner>.Instance);
        try
        {
            var elapsed = Stopwatch.StartNew();
            var result = await runner.RunAsync(
                    BuildSilentGrandchildCommand(startedMarker),
                    TimeoutSeconds,
                    static (_, _) => Task.CompletedTask,
                    TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            elapsed.Stop();

            Assert.True(result.TimedOut, $"Expected a timeout, got exit code {result.ExitCode}.");
            Assert.Equal(-1, result.ExitCode);
            // The deadline plus the runner's bounded termination wait (10 s): never the grandchild's 300 s.
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(TimeoutSeconds + 15), $"The run ended after {elapsed.Elapsed}.");

            var settle = Stopwatch.StartNew();
            while (health.ActiveProcessCount > 0 && settle.Elapsed < TimeSpan.FromSeconds(10))
                await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);
            Assert.True(health.ActiveProcessCount == 0,
                "Still running after the timeout: " + string.Join(" | ", health.DescribeActiveProcesses()));
            if (TryReadProcessId(startedMarker, out var grandchildId))
                Assert.False(IsRunning(grandchildId), $"The grandchild (PID {grandchildId}) survived the timeout.");
        }
        finally
        {
            File.Delete(startedMarker);
        }
    }

    // Nightly runs 4074 to 4523 (2026-12-04): the compile outlived its 30 min timeout by an hour. A descendant whose
    // parent already ended (the build's own process killed by the out-of-memory killer, a background job of a shell
    // that returned) is no longer under the root: a walk of the tree by parent id, the snapshot and
    // Process.Kill(entireProcessTree) alike, cannot reach it. It must still be killed when the step is stopped.
    [Fact]
    public async Task RunAsync_Cancelled_KillsADescendantOrphanedBeforeTheStop()
    {
        var startedMarker = Path.Combine(Path.GetTempPath(), $"aetheus-orphan-{Guid.NewGuid():N}.marker");
        var health = new AgentRuntimeHealth(TimeProvider.System);
        var runner = new ExecutorProcessRunner(health, NullLogger<ExecutorProcessRunner>.Instance);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var orphanId = 0;
        try
        {
            var execution = runner.RunAsync(
                BuildOrphaningCommand(startedMarker),
                timeoutSeconds: RunnerTimeoutSeconds,
                static (_, _) => Task.CompletedTask,
                cancellation.Token);

            // The root ends once its child announced itself; the child keeps the output pipes, so the run goes on.
            var wait = Stopwatch.StartNew();
            while ((!TryReadProcessId(startedMarker, out orphanId) || health.ActiveProcessCount > 0)
                && !execution.IsCompleted
                && wait.Elapsed < TimeSpan.FromSeconds(60))
                await Task.Delay(TimeSpan.FromMilliseconds(25), TestContext.Current.CancellationToken);
            Assert.True(orphanId > 0, $"The child did not announce itself {wait.ElapsedMilliseconds} ms after the start.");
            Assert.True(health.ActiveProcessCount == 0,
                "The root did not end: " + string.Join(" | ", health.DescribeActiveProcesses()));
            Assert.False(execution.IsCompleted, "The run ended with its root: the orphan does not hold the output pipes.");
            Assert.True(IsRunning(orphanId), $"The orphan (PID {orphanId}) ended by itself before the stop.");

            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => execution.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken));

            var survivor = Stopwatch.StartNew();
            while (IsRunning(orphanId) && survivor.Elapsed < TimeSpan.FromSeconds(10))
                await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);
            Assert.False(IsRunning(orphanId), $"The orphan (PID {orphanId}) survived the stop of its step.");
        }
        finally
        {
            if (orphanId > 0 && IsRunning(orphanId))
            {
                using var leftover = Process.GetProcessById(orphanId);
                leftover.Kill(entireProcessTree: true);
            }
            File.Delete(startedMarker);
        }
    }

    // A root that starts a long-lived child in the background, which inherits the output pipes, waits for it to
    // announce its process id, then ends: the child is orphaned while the step still runs.
    private static ProcessStartInfo BuildOrphaningCommand(string startedMarker)
    {
        var startInfo = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (OperatingSystem.IsWindows())
        {
            var windowsStarted = startedMarker.Replace("'", "''", StringComparison.Ordinal);
            var script = $"[IO.File]::WriteAllText('{windowsStarted}', [string]$PID); Start-Sleep -Seconds {DescendantLifetimeSeconds}";
            var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
            // No quote crosses into cmd (ArgumentList escapes them the C runtime way, which cmd does not read): the
            // marker is named relative to the working directory.
            startInfo.FileName = "cmd.exe";
            startInfo.WorkingDirectory = Path.GetDirectoryName(startedMarker)!;
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/s");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(
                $"start /b powershell.exe -NoLogo -NoProfile -NonInteractive -EncodedCommand {encoded}"
                + $" & for /l %i in (1,1,120) do @(if exist {Path.GetFileName(startedMarker)} (exit 0) else (ping -n 2 127.0.0.1 >nul))");
            return startInfo;
        }

        var linuxStarted = startedMarker.Replace("'", "'\\''", StringComparison.Ordinal);
        startInfo.FileName = "/bin/sh";
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add($"sleep {DescendantLifetimeSeconds} & printf %s \"$!\" > '{linuxStarted}'; sleep 2");
        return startInfo;
    }

    // A shell that writes nothing and waits on a grandchild holding the inherited stdout and stderr pipes for 300 s.
    private static ProcessStartInfo BuildSilentGrandchildCommand(string startedMarker)
    {
        var startInfo = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (OperatingSystem.IsWindows())
        {
            // ping starts in milliseconds (PowerShell takes seconds, longer than the timeout) and keeps stderr open.
            startInfo.FileName = "cmd.exe";
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add($"ping -n {DescendantLifetimeSeconds} 127.0.0.1 >nul");
            return startInfo;
        }

        var linuxStarted = startedMarker.Replace("'", "'\\''", StringComparison.Ordinal);
        startInfo.FileName = "/bin/sh";
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(
            $"/bin/sh -c 'printf %s \"$$\" > \"{linuxStarted}\"; exec sleep {DescendantLifetimeSeconds}' & wait");
        return startInfo;
    }

    // The test waits up to 60 s for the descendant to announce itself, so the runner's own timeout must be
    // longer: at 30 s it ended a slow start by itself (a timed out run, not a cancelled one) when the
    // machine was starved, measured in 22 of 150 runs with 40 runs in parallel. And the descendant outlives
    // that timeout: only the cancellation ends it.
    private const int RunnerTimeoutSeconds = 120;
    private const int DescendantLifetimeSeconds = 300;

    private static bool TryReadProcessId(string marker, out int processId)
    {
        processId = 0;
        try
        {
            return File.Exists(marker) && int.TryParse(File.ReadAllText(marker), out processId) && processId > 0;
        }
        catch (IOException)
        {
            return false; // still being written
        }
    }

    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static ProcessStartInfo BuildDescendantCommand(string startedMarker)
    {
        var startInfo = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (OperatingSystem.IsWindows())
        {
            // Encoded, so no quote crosses the cmd -> powershell boundary: a quoted -Command reached
            // PowerShell as a string literal, which it printed instead of running, so the descendant
            // exited about 0.8 s after its start and never slept.
            var windowsStarted = startedMarker.Replace("'", "''", StringComparison.Ordinal);
            var script = $"[IO.File]::WriteAllText('{windowsStarted}', [string]$PID); Start-Sleep -Seconds {DescendantLifetimeSeconds}";
            var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
            var child = $"powershell.exe -NoLogo -NoProfile -NonInteractive -EncodedCommand {encoded}";
            startInfo.FileName = "cmd.exe";
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/s");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(child);
            return startInfo;
        }

        var linuxStarted = startedMarker.Replace("'", "'\\''", StringComparison.Ordinal);
        startInfo.FileName = "/bin/sh";
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(
            $"/bin/sh -c 'printf %s \"$$\" > \"{linuxStarted}\"; sleep {DescendantLifetimeSeconds}' & wait");
        return startInfo;
    }

    private static ProcessStartInfo BuildStderrCommand()
    {
        var startInfo = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (OperatingSystem.IsWindows())
        {
            startInfo.FileName = "cmd.exe";
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(
                "(echo Volume aetheus-qa-rollback-2848-x Creating)1>&2 & (echo Using config from .jscpd.json)1>&2"
                + " & (echo INFO Detected OS family=ubuntu)1>&2 & (echo ERROR the scan failed)1>&2");
            return startInfo;
        }

        startInfo.FileName = "/bin/sh";
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(
            "printf '%s\\n' 'Volume aetheus-qa-rollback-2848-x Creating' 'Using config from .jscpd.json'"
            + " 'INFO Detected OS family=ubuntu' 'ERROR the scan failed' >&2");
        return startInfo;
    }

    private static ProcessStartInfo BuildSuccessfulCommand()
    {
        var startInfo = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (OperatingSystem.IsWindows())
        {
            startInfo.FileName = "cmd.exe";
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add("exit 0");
            return startInfo;
        }

        startInfo.FileName = "/bin/sh";
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("exit 0");
        return startInfo;
    }
}
