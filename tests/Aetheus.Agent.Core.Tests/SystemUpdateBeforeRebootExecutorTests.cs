// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Executors;
using Aetheus.Agent.Core.Operations;
using Aetheus.Agent.Core.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// O-36: the agent side of the system updates before a scheduled reboot. The helper never runs: a recorded runner plays
/// the output and the exit it is given, and the reporter is substituted, so no apt and no sudo are ever touched. What is
/// asserted is when the helper is started, with which limits, what is reported, and that two updates never overlap.
/// </summary>
public sealed class SystemUpdateBeforeRebootExecutorTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 7, 0, 52, 0, TimeSpan.Zero);
    private const string Deadline = "2026-11-07T01:05:00.0000000Z";

    private readonly RecordedRunner _runner = new();
    private readonly ISystemUpdateResultReporter _reporter = Substitute.For<ISystemUpdateResultReporter>();
    private readonly List<string> _output = [];
    private bool _rebootRequired;

    public SystemUpdateBeforeRebootExecutorTests() =>
        _reporter.ReportAsync(Arg.Any<int>(), Arg.Any<SystemUpdateResultDto>(), Arg.Any<CancellationToken>()).Returns(true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private SystemUpdateBeforeRebootExecutor Executor(bool isLinux = true, SemaphoreSlim? gate = null, TimeSpan? lockWait = null) =>
        new(_runner, _reporter, new FakeTimeProvider(Now), NullLogger<SystemUpdateBeforeRebootExecutor>.Instance,
            fileExists: path => path == SystemUpdateBeforeRebootExecutor.RebootRequiredPath && _rebootRequired,
            isLinux: isLinux, aptGate: gate ?? new SemaphoreSlim(1, 1), lockWait: lockWait ?? TimeSpan.Zero);

    private static Dictionary<string, string> Order(string? notAfter = Deadline, string? taskId = "77")
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (taskId is not null) env["AETHEUS_TASK_ID"] = taskId;
        if (notAfter is not null) env[ServerSystemUpdateOrder.NotAfterEnvVar] = notAfter;
        return env;
    }

    private Task OnOutput(string line, TaskLogLevel level)
    {
        _output.Add(line);
        return Task.CompletedTask;
    }

    private Task<ExecutorResult> RunAsync(SystemUpdateBeforeRebootExecutor executor, Dictionary<string, string>? env = null) =>
        executor.ExecuteAsync(OperationKind.SystemUpdateBeforeReboot, "-", env ?? Order(), 2900, OnOutput, Ct);

    private SystemUpdateResultDto Reported() =>
        (SystemUpdateResultDto)Assert.Single(_reporter.ReceivedCalls(), call => call.GetMethodInfo().Name == "ReportAsync")
            .GetArguments()[1]!;

    [Fact]
    public void Only_the_system_update_order_is_handled()
    {
        var executor = Executor();
        Assert.True(executor.CanHandle(OperationKind.SystemUpdateBeforeReboot));
        Assert.False(executor.CanHandle(OperationKind.SystemPackageUpgrade));
        Assert.False(executor.CanHandle(OperationKind.ServerReboot));
    }

    [Fact]
    public async Task On_windows_the_order_is_an_explicit_no_op()
    {
        var result = await RunAsync(Executor(isLinux: false));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(0, _runner.Calls);
        Assert.Empty(_reporter.ReceivedCalls());
        Assert.Contains(_output, line => line.Contains("Linux agents only", StringComparison.Ordinal));
    }

    // R15-8: an order given from the server page runs the same unit and reports the same way; only its first log line
    // says what it is (it prepares no reboot).
    [Fact]
    public async Task An_on_demand_order_runs_the_same_unit_and_says_it_orders_no_reboot()
    {
        var env = Order();
        env[ServerSystemUpdateOrder.OnDemandEnvVar] = "1";

        var result = await RunAsync(Executor(), env);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(1, _runner.Calls);
        Assert.Equal("Applying the system updates requested from the server page (no reboot is ordered by this task).", _output[0]);
        Assert.DoesNotContain(_output, line => line.Contains("before the scheduled reboot", StringComparison.Ordinal));
        await _reporter.Received(1).ReportAsync(77, Arg.Any<SystemUpdateResultDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_nightly_order_keeps_its_first_line()
    {
        await RunAsync(Executor());

        Assert.Equal("Applying the system updates before the scheduled reboot.", _output[0]);
    }

    [Fact]
    public async Task An_applied_update_reports_its_package_count_and_the_reboot_need()
    {
        _rebootRequired = true;
        _runner.Lines = ["aetheus-system-update: apt-get upgrade", "3 upgraded, 1 newly installed, 0 to remove and 2 not upgraded.", "aetheus-system-update: done"];

        var result = await RunAsync(Executor());

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(1, _runner.Calls);
        Assert.Equal(2900, _runner.TimeoutSeconds);
        await _reporter.Received(1).ReportAsync(77, Arg.Any<SystemUpdateResultDto>(), Arg.Any<CancellationToken>());
        var reported = Reported();
        Assert.Equal(SystemUpdateOutcome.Succeeded, reported.Outcome);
        Assert.Equal(4, reported.UpgradedPackages);
        Assert.Equal(0, reported.ExitCode);
        Assert.True(reported.RebootRequired);
        Assert.Null(reported.Detail);
    }

    [Fact]
    public async Task A_failed_update_reports_its_exit_code_and_the_tail_of_its_output()
    {
        _runner.Lines = [.. Enumerable.Range(1, 60).Select(i => $"line {i}"), "E: Sub-process /usr/bin/dpkg returned an error code (1)"];
        _runner.Result = new ExecutorResult(100, false);

        var result = await RunAsync(Executor());

        Assert.Equal(100, result.ExitCode);
        var reported = Reported();
        Assert.Equal(SystemUpdateOutcome.Failed, reported.Outcome);
        Assert.Equal(100, reported.ExitCode);
        Assert.Null(reported.UpgradedPackages);
        Assert.EndsWith("returned an error code (1)", reported.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("line 21\n", reported.Detail, StringComparison.Ordinal); // only the last 40 lines are kept
        Assert.Contains("line 22", reported.Detail, StringComparison.Ordinal);
        Assert.False(reported.RebootRequired);
    }

    [Theory]
    [InlineData(-1, true)]   // the agent's own limit stopped the helper
    [InlineData(124, false)] // a step of the helper reached its coreutils timeout
    [InlineData(137, false)] // and had to be killed after the grace period
    public async Task A_timeout_is_reported_as_such(int exitCode, bool timedOut)
    {
        _runner.Result = new ExecutorResult(exitCode, timedOut);

        var result = await RunAsync(Executor());

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(SystemUpdateOutcome.TimedOut, Reported().Outcome);
    }

    [Fact]
    public async Task An_order_past_its_deadline_is_never_started_and_says_so()
    {
        var result = await RunAsync(Executor(), Order(notAfter: "2026-11-07T00:50:00.0000000Z"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(0, _runner.Calls);
        var reported = Reported();
        Assert.Equal(SystemUpdateOutcome.Skipped, reported.Outcome);
        Assert.Contains("deadline", reported.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, Deadline)]
    [InlineData("not-a-number", Deadline)]
    public async Task An_order_without_a_task_id_is_refused_without_running_anything(string? taskId, string notAfter)
    {
        var result = await RunAsync(Executor(), Order(notAfter, taskId));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(0, _runner.Calls);
        Assert.Empty(_reporter.ReceivedCalls());
    }

    [Fact]
    public async Task An_order_without_a_deadline_is_never_started()
    {
        var result = await RunAsync(Executor(), Order(notAfter: null));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(0, _runner.Calls);
        Assert.Equal(SystemUpdateOutcome.Skipped, Reported().Outcome);
    }

    [Fact]
    public async Task Two_updates_never_overlap_the_second_is_not_started_while_the_first_holds_the_apt_lock()
    {
        var gate = new SemaphoreSlim(1, 1);
        var release = new TaskCompletionSource();
        _runner.Gate = release.Task;
        var first = RunAsync(Executor(gate: gate));
        await _runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        // Bounded: without the shared lock the second update would start the helper and block on it.
        var second = await RunAsync(Executor(gate: gate)).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.NotEqual(0, second.ExitCode);
        Assert.Equal(1, _runner.Calls);
        Assert.Contains(_output, line => line.Contains("another apt operation", StringComparison.Ordinal));
        release.SetResult();
        Assert.Equal(0, (await first).ExitCode);
        Assert.Equal(1, gate.CurrentCount); // released once the first one ended
    }

    [Fact]
    public async Task A_lost_report_never_changes_the_task_result()
    {
        _reporter.ReportAsync(Arg.Any<int>(), Arg.Any<SystemUpdateResultDto>(), Arg.Any<CancellationToken>()).Returns(false);
        _runner.Lines = ["0 upgraded, 0 newly installed, 0 to remove and 0 not upgraded."];

        var result = await RunAsync(Executor());

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(0, Reported().UpgradedPackages);
    }

    [Theory]
    [InlineData("12 upgraded, 1 newly installed, 0 to remove and 3 not upgraded.", 13)]
    [InlineData("0 upgraded, 0 newly installed, 0 to remove and 0 not upgraded.", 0)]
    [InlineData("Reading package lists...", null)]
    [InlineData("[stderr] 12 upgraded", null)]
    public void The_apt_summary_line_gives_the_package_count(string line, int? expected) =>
        Assert.Equal(expected, AptUpgradeSummary.Count(line));

    [Fact]
    public void The_production_runner_only_starts_the_update_unit_through_sudo() =>
        Assert.Equal(["-n", "/bin/systemctl", "--no-block", "start", "aetheus-system-update.service"], SystemUpdateUnitRunner.StartArgv);

    /// <summary>Plays the given output and exit; counts the calls; can hold the run open to test the lock.</summary>
    private sealed class RecordedRunner : ISystemUpdateCommandRunner
    {
        public IReadOnlyList<string> Lines { get; set; } = [];
        public ExecutorResult Result { get; set; } = new(0, false);
        public Task Gate { get; set; } = Task.CompletedTask;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }
        public int TimeoutSeconds { get; private set; }

        public async Task<ExecutorResult> RunAsync(
            int timeoutSeconds, Func<string, TaskLogLevel, Task> onOutput, ILogger logger, CancellationToken cancellationToken)
        {
            Calls++;
            TimeoutSeconds = timeoutSeconds;
            Started.TrySetResult();
            await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            foreach (var line in Lines)
                await onOutput(line, TaskLogLevel.Info).ConfigureAwait(false);
            return Result;
        }
    }
}
