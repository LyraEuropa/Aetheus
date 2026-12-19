// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using Aetheus.Agent.Core.Configuration;
using Aetheus.Agent.Core.Executors;
using Microsoft.Extensions.Options;

namespace Aetheus.Agent.Windows.Executors;

public sealed class WindowsShellExecutor : ShellExecutorBase
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);
    private readonly PowerShellSelection _selection;

    public WindowsShellExecutor(
        ICommandValidator commandValidator,
        IOptions<AetheusAgentOptions> options,
        ExecutorProcessRunner processRunner,
        ILogger<WindowsShellExecutor> logger)
        : base(commandValidator, options, processRunner, logger)
    {
        _selection = new PowerShellSelection(() => ProbePwsh(logger));
    }

    private static PowerShellProbeResult ProbePwsh(ILogger logger)
    {
        const string candidate = PowerShellSelection.PowerShell7;
        try
        {
            var psi = new ProcessStartInfo(candidate, "-NoLogo -NoProfile -NonInteractive -Command \"exit 0\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var process = Process.Start(psi);
            if (process is null)
            {
                logger.LogDebug("PowerShell probe {Candidate} could not be started", candidate);
                return PowerShellProbeResult.Unavailable;
            }
            if (!process.WaitForExit((int)ProbeTimeout.TotalMilliseconds))
            {
                // A slow start (first launch after a reboot, antivirus, a host busy with a build) is not an absence:
                // the next step probes again (W-2).
                logger.LogInformation(
                    "PowerShell probe {Candidate} exceeded {TimeoutSeconds}s and will be terminated",
                    candidate,
                    ProbeTimeout.TotalSeconds);
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
                return PowerShellProbeResult.TimedOut;
            }
            if (process.ExitCode == 0) return PowerShellProbeResult.Available;
            logger.LogDebug(
                "PowerShell probe {Candidate} exited with code {ExitCode}",
                candidate,
                process.ExitCode);
            return PowerShellProbeResult.Unavailable;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
            or InvalidOperationException
            or NotSupportedException)
        {
            logger.LogDebug(ex, "PowerShell probe {Candidate} is unavailable", candidate);
            return PowerShellProbeResult.Unavailable;
        }
    }

    protected override ProcessStartInfo BuildProcessStartInfo(string command)
    {
        var choice = _selection.Resolve();
        if (choice.ReportFallback && choice.Probe == PowerShellProbeResult.TimedOut)
        {
            Logger.LogWarning(
                "PowerShell 7 (pwsh) did not answer its probe; this step runs under Windows PowerShell 5.1 and pwsh is probed again on the next step");
        }
        else if (choice.ReportFallback)
        {
            Logger.LogWarning(
                "PowerShell 7 (pwsh) is not available; steps run under Windows PowerShell 5.1 until the agent restarts");
        }
        return PowerShellSelection.StartInfo(choice.Shell, command);
    }

    protected override void LogExecution(int timeoutSeconds) =>
        Logger.LogDebug("Executing PowerShell command (timeout={Timeout}s)", timeoutSeconds);
}
