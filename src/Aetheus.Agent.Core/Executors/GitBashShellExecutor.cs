// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Aetheus.Agent.Core.Executors;

/// <summary>
/// PLAN-003 L51: runs the <see cref="ExecutorType.PosixShell"/> tasks of a Windows agent, the <c>shell:</c> steps of a
/// stage that demands <c>shell.posix</c>, under Git for Windows' bash (<see cref="PosixShellLocator"/>) instead of
/// PowerShell. The control plane sends the POSIX script the Linux agent would run; it is written to a script file
/// (UTF-8, LF line ends) rather than passed on the command line, which Windows bounds to 32,767 characters while a
/// pipeline step can be longer, and the file is removed when the step ends. Registered by the Windows agent only: a Linux
/// agent's own shell executor is already bash, and the control plane never sends it this executor type.
/// </summary>
public sealed class GitBashShellExecutor : ShellExecutorBase
{
    private static readonly UTF8Encoding Utf8WithoutBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>D22-WLANG: what PowerShellSelection.Utf8Prelude does for the PowerShell steps. A native tool that writes in
    /// the code page of its console (dotnet-coverage, 850 on a French host) writes UTF-8 instead, which is how the agent
    /// reads the step. On the first line of the step, so that the line numbers bash reports stay those of the step.</summary>
    private static readonly string Utf8ConsolePrelude =
        $"'{Path.Combine(Environment.SystemDirectory, "chcp.com").Replace('\\', '/')}' 65001 >/dev/null; ";

    private readonly Func<string?> _locate;
    private readonly ConcurrentDictionary<ProcessStartInfo, string> _scripts = new();

    public GitBashShellExecutor(
        ICommandValidator commandValidator,
        IOptions<AetheusAgentOptions> options,
        ExecutorProcessRunner processRunner,
        ILogger<GitBashShellExecutor> logger)
        : this(commandValidator, options, processRunner, logger, PosixShellLocator.Find)
    {
    }

    internal GitBashShellExecutor(
        ICommandValidator commandValidator,
        IOptions<AetheusAgentOptions> options,
        ExecutorProcessRunner processRunner,
        ILogger logger,
        Func<string?> locate)
        : base(commandValidator, options, processRunner, logger)
    {
        _locate = locate;
    }

    public override ExecutorType Type => ExecutorType.PosixShell;

    // Looked up for every step: Git installed or removed since the agent started is seen at once, as the heartbeat
    // sees it for the capability.
    protected override string? UnavailableReason() =>
        _locate() is null
            ? "This step demands shell.posix, but Git for Windows' bash.exe was not found on this agent (Program Files\\Git\\bin, "
              + "or beside the git.exe of the machine PATH); install Git for Windows, or run the stage on a Linux agent."
            : null;

    protected override ProcessStartInfo BuildProcessStartInfo(string command)
    {
        var bash = _locate()
            ?? throw new InvalidOperationException("Git for Windows' bash.exe is not available on this agent.");
        var script = Path.Combine(Path.GetTempPath(), $"aetheus-step-{Guid.NewGuid():N}.sh");
        File.WriteAllText(script, Utf8ConsolePrelude + command.ReplaceLineEndings("\n"), Utf8WithoutBom);
        var startInfo = new ProcessStartInfo
        {
            FileName = bash,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8WithoutBom,
            StandardErrorEncoding = Utf8WithoutBom,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        // No profile or rc file: a step behaves the same on every host, as the PowerShell steps do (-NoProfile).
        startInfo.ArgumentList.Add("--noprofile");
        startInfo.ArgumentList.Add("--norc");
        startInfo.ArgumentList.Add(script.Replace('\\', '/'));
        _scripts[startInfo] = script;
        return startInfo;
    }

    protected override void ReleaseProcessResources(ProcessStartInfo startInfo)
    {
        if (!_scripts.TryRemove(startInfo, out var script)) return;
        try
        {
            File.Delete(script);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The step's result stands; the script (which may hold resolved secrets) is named so it can be removed.
            Logger.LogWarning(ex, "Could not remove the step script {Script}", script);
        }
    }

    protected override void LogExecution(int timeoutSeconds) =>
        Logger.LogDebug("Executing POSIX shell command under Git for Windows' bash (timeout={Timeout}s)", timeoutSeconds);
}
