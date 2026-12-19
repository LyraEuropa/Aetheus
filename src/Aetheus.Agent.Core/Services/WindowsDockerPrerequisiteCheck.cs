// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Agent.Core.Services;

/// <summary>
/// PLAN-002 L2 (ADR-065): once at the start of the Windows agent, says in its journal (the Windows Event Log) whether
/// the Docker engine answers this agent, which kind of engine it is, and otherwise what the PC must provide. A Windows
/// agent runs the Linux-only steps (security scanners, jscpd, the QA stack) in Linux containers of the signed-in user's
/// Docker; without it the backend refuses those steps. The heartbeat keeps reporting the live availability
/// (<see cref="DockerProbe"/>, every slow-inventory period); this line is the operator's starting point.
/// </summary>
public sealed class WindowsDockerPrerequisiteCheck(IShellRunner shell, ILogger<WindowsDockerPrerequisiteCheck> logger)
    : BackgroundService
{
    /// <summary>What a Windows PC must provide for the agent to reach Docker.</summary>
    internal const string Prerequisite =
        "A Windows agent reaches Docker only through a Linux engine running for a signed-in user: Docker Desktop started " +
        "at sign-in (with automatic sign-in on a dedicated PC) and the agent's account in docker-users (set by the " +
        "installer), or Docker Engine installed in WSL and exposed to the agent's account. Until then, the steps that " +
        "need Docker (security scanners, jscpd, QA) are refused on this agent.";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var (available, message) = await DescribeAsync(shell, stoppingToken).ConfigureAwait(false);
        if (available is false)
            logger.LogWarning("Docker prerequisite (ADR-065): {DockerStatus}", message);
        else
            logger.LogInformation("Docker prerequisite (ADR-065): {DockerStatus}", message);
    }

    /// <summary>The state of the Docker engine for this agent: <c>true</c> with a Linux engine, <c>false</c> with an
    /// engine that cannot run the platform's Linux images (Docker Desktop in Windows-containers mode), <c>null</c>
    /// when no engine answers (not started yet, session closed, no access), with the sentence for the journal.</summary>
    internal static async Task<(bool? Available, string Message)> DescribeAsync(IShellRunner shell, CancellationToken ct)
    {
        ShellExecResult result;
        try
        {
            result = await shell.RunExecAsync(
                "docker", ["info", "--format", "{{.OSType}} {{.ServerVersion}}"], ct,
                AgentRuntimeDefaults.CapabilityProbeTimeout).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, "the Docker engine did not answer in time; the heartbeat keeps probing it. " + Prerequisite);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, $"the docker command could not run ({ex.GetType().Name}: {ex.Message}). " + Prerequisite);
        }

        if (result.ExitCode != 0)
            return (null, $"the Docker engine does not answer this agent ({FirstLine(result.StdErr)}). " + Prerequisite);
        var answer = result.StdOut.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var osType = answer.Length > 0 ? answer[0] : string.Empty;
        var version = answer.Length > 1 ? answer[1] : "unknown";
        if (!string.Equals(osType, "linux", StringComparison.OrdinalIgnoreCase))
            return (false, $"the Docker engine answers with a '{osType}' engine (version {version}): the platform's images " +
                           "are Linux images, so switch Docker Desktop to Linux containers.");
        return (true, $"the Docker engine answers this agent: Linux engine {version}. Steps that need Docker run here " +
                      "while Docker Desktop keeps running in the signed-in session.");
    }

    private static string FirstLine(string text)
    {
        var line = text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(item => item.Trim()).FirstOrDefault(item => item.Length > 0);
        return line ?? "no error text";
    }
}
