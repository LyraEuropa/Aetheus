// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;
using System.Text;
using Aetheus.Agent.Core.Configuration;
using Aetheus.Agent.Core.Executors;
using Aetheus.Agent.Core.Services;
using Aetheus.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Agent.Core.Tests;

/// <summary>PLAN-003 L51: the Windows agent runs the shell steps of a <c>shell.posix</c> stage under Git for Windows'
/// bash. Without that bash the step fails with the reason and nothing starts (never PowerShell instead); with it, a real
/// bash runs the POSIX script, longer than the 32,767 characters a Windows command line holds, with the step's
/// environment, its UTF-8 output and its exit code, and the script file is gone afterwards.</summary>
[Collection(ProcessSpawningTestCollection.Name)]
public sealed class GitBashShellExecutorTests
{
    private readonly ConcurrentQueue<(string Line, TaskLogLevel Level)> _output = new();

    private GitBashShellExecutor Executor(Func<string?> locate)
    {
        var validator = Substitute.For<ICommandValidator>();
        validator.IsAllowed(Arg.Any<string>()).Returns(true);
        validator.GetDangerousEnvironmentVariableNames(Arg.Any<Dictionary<string, string>>()).Returns([]);
        return new GitBashShellExecutor(
            validator,
            Microsoft.Extensions.Options.Options.Create(new AetheusAgentOptions { WorkDirectory = string.Empty }),
            new ExecutorProcessRunner(new AgentRuntimeHealth(TimeProvider.System), NullLogger<ExecutorProcessRunner>.Instance),
            NullLogger.Instance,
            locate);
    }

    private Task Record(string line, TaskLogLevel level)
    {
        _output.Enqueue((line, level));
        return Task.CompletedTask;
    }

    [Fact]
    public void ItTakesThePosixShellTasks()
    {
        Assert.Equal(ExecutorType.PosixShell, Executor(() => null).Type);
    }

    [Fact]
    public async Task WithoutGitBash_TheStepFailsWithTheReason_AndNothingStarts()
    {
        var result = await Executor(() => null).ExecuteAsync(
            "set -e\necho never", [], 60, Record, TestContext.Current.CancellationToken);

        Assert.Equal(-1, result.ExitCode);
        Assert.Equal(TaskFailureCodes.InfrastructureMismatch, result.FailureCode);
        Assert.Contains("Git for Windows' bash.exe was not found", result.FailureReason, StringComparison.Ordinal);
        Assert.Contains(_output, entry => entry.Level == TaskLogLevel.Error && entry.Line == result.FailureReason);
        Assert.DoesNotContain(_output, entry => entry.Line == "never");
    }

    [PlatformFact("windows")]
    public async Task WithGitBash_ALongPosixScriptRuns_WithItsEnvironmentOutputAndExitCode_AndLeavesNoScript()
    {
        var bash = PosixShellLocator.Find();
        Assert.NotNull(bash);
        Assert.DoesNotContain(@"\system32\", bash, StringComparison.OrdinalIgnoreCase);
        var scriptsBefore = Directory.GetFiles(Path.GetTempPath(), "aetheus-step-*.sh").ToHashSet();
        var script = new StringBuilder("set -eu\r\n")
            .Append('#', 40_000).Append("\r\n")
            .Append("test -n \"$BASH_VERSION\"\n")
            .Append("case \"$STEP_VALUE\" in déjà) echo \"value: $STEP_VALUE\" ;; *) exit 9 ;; esac\n")
            .Append("printf '%s\\n' 'Échec à l'\\''étape' >&2\n")
            .Append("echo \"##aetheus[setvariable name=FROM_BASH]$(uname -s | cut -c1-5)\"\n")
            .Append("exit 3\n")
            .ToString();

        var result = await Executor(PosixShellLocator.Find).ExecuteAsync(
            script, new Dictionary<string, string> { ["STEP_VALUE"] = "déjà" }, 60, Record, TestContext.Current.CancellationToken);

        Assert.Equal(3, result.ExitCode);
        var lines = _output.Select(entry => entry.Line).ToList();
        Assert.Contains("value: déjà", lines);
        Assert.Contains("[stderr] Échec à l'étape", lines);
        Assert.Contains("##aetheus[setvariable name=FROM_BASH]MINGW", lines);
        Assert.All(Directory.GetFiles(Path.GetTempPath(), "aetheus-step-*.sh"), file => Assert.Contains(file, scriptsBefore));
    }

    /// <summary>D22-WLANG: on a French Windows the .NET tools of a step answered in French ("Échoué"), and a tool that writes in
    /// the code page of its console (850) reached the log without its accents.</summary>
    [PlatformFact("windows")]
    public async Task WithGitBash_TheDotnetToolsSpeakEnglish_AndTheConsoleIsUtf8_FromTheFirstLineOfTheStep()
    {
        var result = await Executor(PosixShellLocator.Find).ExecuteAsync(
            "echo \"language: $DOTNET_CLI_UI_LANGUAGE, line: $LINENO\"\nchcp.com",
            [], 60, Record, TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(_output, entry => entry.Line == "language: en, line: 1");
        Assert.Contains(_output, entry => entry.Line.Contains("65001", StringComparison.Ordinal));
        Assert.DoesNotContain(_output, entry => entry.Level == TaskLogLevel.Error);
    }

    [PlatformFact("windows")]
    public async Task AStepThatAsksForAnotherLanguage_KeepsIt()
    {
        await Executor(PosixShellLocator.Find).ExecuteAsync(
            "echo \"language: $DOTNET_CLI_UI_LANGUAGE\"",
            new Dictionary<string, string> { ["DOTNET_CLI_UI_LANGUAGE"] = "de" }, 60, Record, TestContext.Current.CancellationToken);

        Assert.Contains(_output, entry => entry.Line == "language: de");
    }
}
