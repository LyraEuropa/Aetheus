// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Executors;
using Aetheus.Agent.Core.Operations;
using Aetheus.Agent.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// O-36: how the agent drives the root update unit. systemctl and sudo are a substituted shell that plays the unit's states
/// in order; the helper's log is a string the test writes. Nothing is started on this machine.
/// </summary>
public sealed class SystemUpdateUnitRunnerTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 7, 0, 52, 0, TimeSpan.Zero);

    private readonly IShellRunner _shell = Substitute.For<IShellRunner>();
    private readonly FakeTimeProvider _clock = new(Now);
    private readonly Queue<string> _states = new();
    private readonly List<string> _output = [];
    private string? _log;
    private string? _logOnceEnded;
    private int _startExit;
    private bool _sawRunning;

    public SystemUpdateUnitRunnerTests()
    {
        _shell.RunExecAsync("systemctl", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .Returns(_ =>
            {
                // Each poll moves the clock on, as the real wait would.
                _clock.Advance(TimeSpan.FromSeconds(5));
                var state = _states.Count > 1 ? _states.Dequeue() : _states.Peek();
                // The helper rewrites its log while it runs: once a running unit has ended, the log is the new one.
                if (UnitState.Parse(state).Running) _sawRunning = true;
                else if (_sawRunning && _logOnceEnded is not null) _log = _logOnceEnded;
                return new ShellExecResult(0, state, string.Empty);
            });
        _shell.RunExecAsync("sudo", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .Returns(_ => new ShellExecResult(_startExit, string.Empty, _startExit == 0 ? string.Empty : "sudo: a password is required"));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string State(string active, string result = "success", int status = 0) =>
        $"ActiveState={active}\nResult={result}\nExecMainStatus={status}\n";

    private static string Log(DateTimeOffset started, params string[] lines) =>
        string.Join('\n', [$"aetheus-system-update: started {started.ToUnixTimeSeconds()}", .. lines]) + "\n";

    private Task<ExecutorResult> RunAsync(int timeoutSeconds = 3000) =>
        new SystemUpdateUnitRunner(_shell, _clock, _ => _log, TimeSpan.Zero)
            .RunAsync(timeoutSeconds, (line, _) => { _output.Add(line); return Task.CompletedTask; },
                NullLogger.Instance, Ct);

    [Fact]
    public async Task The_unit_is_started_then_followed_and_its_log_gives_the_result()
    {
        _log = Log(Now.AddDays(-1), "yesterday", "aetheus-system-update: exit 0");
        _logOnceEnded = Log(Now.AddSeconds(3), "3 upgraded, 0 newly installed, 0 to remove and 0 not upgraded.", "aetheus-system-update: exit 0");
        foreach (var state in new[] { State("inactive"), State("activating"), State("active"), State("inactive") }) _states.Enqueue(state);

        var result = await RunAsync();

        Assert.Equal(new ExecutorResult(0, false), result);
        await _shell.Received(1).RunExecAsync("sudo",
            Arg.Is<IReadOnlyList<string>>(argv => argv.SequenceEqual(SystemUpdateUnitRunner.StartArgv)), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>());
        Assert.Contains("3 upgraded, 0 newly installed, 0 to remove and 0 not upgraded.", _output);
        Assert.DoesNotContain("yesterday", _output);
    }

    [Fact]
    public async Task A_failed_run_returns_the_helpers_exit_code()
    {
        _logOnceEnded = Log(Now.AddSeconds(1), "E: Could not get lock", "aetheus-system-update: exit 100");
        foreach (var state in new[] { State("inactive"), State("active"), State("failed", "exit-code", 100) }) _states.Enqueue(state);

        var result = await RunAsync();

        Assert.Equal(new ExecutorResult(100, false), result);
        Assert.Contains("E: Could not get lock", _output);
    }

    [Fact]
    public async Task A_unit_killed_at_its_own_limit_is_a_timeout()
    {
        _logOnceEnded = Log(Now.AddSeconds(1), "aetheus-system-update: apt-get upgrade");
        foreach (var state in new[] { State("inactive"), State("active"), State("failed", "timeout", 0) }) _states.Enqueue(state);

        var result = await RunAsync();

        Assert.True(result.TimedOut);
    }

    [Fact]
    public async Task The_tasks_limit_ends_the_wait_as_a_timeout_and_the_unit_goes_on()
    {
        _log = Log(Now.AddSeconds(1), "aetheus-system-update: apt-get upgrade");
        _states.Enqueue(State("inactive"));
        _states.Enqueue(State("active"));

        var result = await RunAsync(timeoutSeconds: 120);

        Assert.True(result.TimedOut);
        Assert.Contains(_output, line => line.Contains("goes on", StringComparison.Ordinal));
        Assert.True(_clock.GetUtcNow() - Now < TimeSpan.FromSeconds(120), "stopped inside the task's own limit");
    }

    [Fact]
    public async Task A_unit_already_running_is_followed_not_started_twice()
    {
        _logOnceEnded = Log(Now.AddMinutes(-3), "aetheus-system-update: exit 0");
        foreach (var state in new[] { State("active"), State("active"), State("inactive") }) _states.Enqueue(state);

        var result = await RunAsync();

        Assert.Equal(0, result.ExitCode);
        await _shell.DidNotReceive().RunExecAsync("sudo", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>());
        Assert.Contains(_output, line => line.Contains("already running", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refused_start_is_a_failure_with_sudos_answer()
    {
        _startExit = 1;
        _states.Enqueue(State("inactive"));

        var result = await RunAsync();

        Assert.Equal(1, result.ExitCode);
        Assert.Contains(_output, line => line.Contains("a password is required", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_unit_that_never_rewrites_its_log_did_not_run()
    {
        _log = Log(Now.AddDays(-1), "aetheus-system-update: exit 0");
        _states.Enqueue(State("inactive"));

        var result = await RunAsync();

        Assert.Equal(1, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Contains(_output, line => line.Contains("did not run", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_dbus_a_fresh_exit_line_ends_the_wait()
    {
        // systemctl show cannot reach systemd: every call fails. The run began after the order and wrote its exit line.
        _shell.RunExecAsync("systemctl", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .Returns(_ =>
            {
                _clock.Advance(TimeSpan.FromSeconds(5));
                return new ShellExecResult(1, string.Empty, "Failed to connect to bus: No such file or directory");
            });
        _log = Log(Now.AddSeconds(1), "4 upgraded, 0 newly installed, 0 to remove and 0 not upgraded.", "aetheus-system-update: exit 0");

        var result = await RunAsync();

        Assert.Equal(new ExecutorResult(0, false), result);
        Assert.Contains("4 upgraded, 0 newly installed, 0 to remove and 0 not upgraded.", _output);
        Assert.True(_clock.GetUtcNow() - Now < TimeSpan.FromMinutes(1), "no wait for the deadline");
    }

    [Fact]
    public async Task Without_dbus_an_older_exit_line_is_not_the_end_of_this_run()
    {
        _shell.RunExecAsync("systemctl", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .Returns(_ =>
            {
                _clock.Advance(TimeSpan.FromSeconds(5));
                return new ShellExecResult(1, string.Empty, "Failed to connect to bus: No such file or directory");
            });
        _log = Log(Now.AddDays(-1), "aetheus-system-update: exit 0");

        var result = await RunAsync(timeoutSeconds: 120);

        Assert.True(result.TimedOut);
    }
}
