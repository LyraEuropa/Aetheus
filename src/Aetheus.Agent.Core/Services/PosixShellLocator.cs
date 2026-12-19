// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Agent.Core.Services;

/// <summary>
/// PLAN-003 L51: the bash this agent runs a POSIX <c>shell:</c> step with, the fact behind
/// <see cref="AgentCapabilities.PosixShell"/>. On Linux it is <c>/bin/bash</c>, the shell the Linux executor has always
/// used. On Windows it is Git for Windows' <c>bin\bash.exe</c> (the bash the "(Windows)" twins of the templates already
/// call, ADR-064): in a Program Files root, or beside the <c>cmd\git.exe</c> the machine PATH holds. Never the
/// <c>bash.exe</c> of System32 or WindowsApps, the WSL launcher, which would run the script in a Linux distribution
/// without the workspace's paths, the agent's tools or its environment. A host fact read by enrollment, the heartbeat
/// and the Git bash executor, so it lives with the other host probes (<see cref="DockerProbe"/>): placed under
/// Executors, it made Services and Executors depend on each other (architecture-cycle guard).
/// </summary>
public static class PosixShellLocator
{
    public const string LinuxBash = "/bin/bash";

    /// <summary>The bash of this host, or null when it has none.</summary>
    public static string? Find() =>
        Find(OperatingSystem.IsWindows(), File.Exists, Environment.GetEnvironmentVariable);

    /// <summary><see cref="Find()"/> over an injected file system and environment, for the tests.</summary>
    internal static string? Find(bool windows, Func<string, bool> fileExists, Func<string, string?> variable)
    {
        if (!windows) return fileExists(LinuxBash) ? LinuxBash : null;
        return WindowsCandidates(fileExists, variable).FirstOrDefault(fileExists);
    }

    private static IEnumerable<string> WindowsCandidates(Func<string, bool> fileExists, Func<string, string?> variable)
    {
        foreach (var root in new[] { variable("ProgramFiles"), variable("ProgramW6432"), variable("ProgramFiles(x86)") })
        {
            if (!string.IsNullOrWhiteSpace(root))
                yield return Path.Combine(root, "Git", "bin", "bash.exe");
        }

        // Git for Windows installed elsewhere: the directory of its git.exe on PATH is <root>\cmd (or <root>\bin), and
        // its bash is <root>\bin\bash.exe. Only a directory holding git.exe counts, so System32 never does.
        var path = variable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!fileExists(Path.Combine(directory, "git.exe"))) continue;
            var root = Path.GetDirectoryName(directory.TrimEnd('\\', '/'));
            if (!string.IsNullOrEmpty(root))
                yield return Path.Combine(root, "bin", "bash.exe");
        }
    }
}
