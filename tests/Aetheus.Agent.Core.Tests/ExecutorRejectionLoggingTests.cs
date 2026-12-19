// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using Aetheus.Agent.Core.Configuration;
using Aetheus.Agent.Core.Executors;
using Aetheus.Agent.Core.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aetheus.Agent.Core.Tests;

/// <summary>Audit AC-3 (2026-12-06): the command an executor receives already carries its resolved pipeline
/// secrets, and the validator's refusal reason quotes the refused segment. The reason goes to the task log, which
/// the control plane masks; the agent's own log (systemd journal, event log) never quotes it.</summary>
public sealed class ExecutorRejectionLoggingTests
{
    private const string Secret = "s3cr3t-Token-4711";

    // A single-line command with a resolved secret and a pipe: refused by the default allow-list.
    private const string Command = "curl -sf -H Authorization:" + Secret + " https://example.invalid/api | jq .";

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    private sealed class NeverStartedShellExecutor(ILogger logger)
        : ShellExecutorBase(
            new CommandValidator(Microsoft.Extensions.Options.Options.Create(new AetheusAgentOptions())),
            Microsoft.Extensions.Options.Options.Create(new AetheusAgentOptions()),
            new ExecutorProcessRunner(new AgentRuntimeHealth(TimeProvider.System), NullLogger<ExecutorProcessRunner>.Instance),
            logger)
    {
        protected override ProcessStartInfo BuildProcessStartInfo(string command) =>
            throw new InvalidOperationException("A refused command must never reach a process.");

        protected override void LogExecution(int timeoutSeconds)
        {
        }
    }

    [Fact]
    public async Task ARefusedShellCommand_KeepsItsReasonInTheTaskLog_ButNeverQuotesTheCommandInTheAgentLog()
    {
        var logger = new RecordingLogger<ShellExecutorBase>();
        var log = new OutputLog();

        var result = await new NeverStartedShellExecutor(logger)
            .ExecuteAsync(Command, [], 30, log.Write, TestContext.Current.CancellationToken);

        Assert.Equal(-1, result.ExitCode);
        Assert.True(log.Has("Command blocked by security policy - Blocked metacharacter in segment", TaskLogLevel.Error));
        Assert.NotEmpty(logger.Messages);
        Assert.DoesNotContain(logger.Messages, message => message.Contains(Secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARefusedDockerExecCommand_NeverQuotesTheCommandInTheAgentLog()
    {
        var logger = new RecordingLogger<DockerExecutor>();
        var log = new OutputLog();
        var executor = new DockerExecutor(
            new CommandValidator(Microsoft.Extensions.Options.Options.Create(new AetheusAgentOptions())),
            Microsoft.Extensions.Options.Options.Create(new AetheusAgentOptions()),
            new ExecutorProcessRunner(new AgentRuntimeHealth(TimeProvider.System), NullLogger<ExecutorProcessRunner>.Instance),
            logger);

        var result = await executor.ExecuteAsync("web-1 " + Command, [], 30, log.Write, TestContext.Current.CancellationToken);

        Assert.Equal(-1, result.ExitCode);
        Assert.True(log.Has("Command blocked by security policy - Blocked metacharacter in segment", TaskLogLevel.Error));
        Assert.NotEmpty(logger.Messages);
        Assert.DoesNotContain(logger.Messages, message => message.Contains(Secret, StringComparison.Ordinal));
    }
}
