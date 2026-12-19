// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using Aetheus.Tests.Shared;

namespace Aetheus.Agent.Core.Tests;

public sealed class WindowsInstallerPathSafetyTests
{
    [PlatformFact("windows")]
    public async Task Validator_AcceptsSeparateApplicationAndDataDirectories()
    {
        var root = Path.Combine(Path.GetTempPath(), $"aetheus-path-safety-{Guid.NewGuid():N}");

        var result = await RunAsync(Path.Combine(root, "install"), Path.Combine(root, "work"));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("PATHS_VALID", result.Output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData(@"C:\", @"C:\ProgramData\AetheusAgent")]
    [InlineData(@"C:\Program Files\AetheusAgent", @"C:\")]
    [InlineData(@"C:\Windows\AetheusAgent", @"C:\ProgramData\AetheusAgent")]
    [InlineData(@"C:\Program Files\AetheusAgent", @"C:\Program Files\AetheusAgent\work")]
    public async Task Validator_RejectsRootsSystemDirectoriesAndOverlaps(string installDir, string workDir)
    {
        var result = await RunAsync(installDir, workDir);

        Assert.NotEqual(0, result.ExitCode);
    }

    // ADR-064: the installer proves enrollment from the agent's own lines, the signals install-agent-linux.sh
    // reads from journald. It used to look for log files the agent never wrote, so every install failed closed.
    [PlatformTheory("windows")]
    [InlineData("Enrolled successfully. Server ID: 4\nInitial heartbeat sent; agent contract is ready", "ENROLLMENT_READY")]
    [InlineData("Agent already enrolled with Server ID 4\nInitial heartbeat sent; agent contract is ready", "ENROLLMENT_READY")]
    [InlineData("Enrolled successfully. Server ID: 4\nHeartbeat service started (interval: 30s)", "ENROLLMENT_PENDING")]
    [InlineData("Enrolling agent with server https://localhost:5301...\nEnrollment HTTP call to https://localhost:5301 failed", "ENROLLMENT_FAILED")]
    [InlineData("No registration token configured. Set Aetheus:RegistrationToken in appsettings.json", "ENROLLMENT_FAILED")]
    [InlineData("", "ENROLLMENT_PENDING")]
    public async Task EnrollmentProof_ClassifiesTheAgentLinesLikeTheLinuxInstaller(string agentLines, string expected)
    {
        var file = Path.Combine(Path.GetTempPath(), $"aetheus-enrollment-{Guid.NewGuid():N}.log");
        await File.WriteAllTextAsync(file, agentLines, TestContext.Current.CancellationToken);
        try
        {
            var result = await RunScriptAsync("-ClassifyEnrollmentLog", file);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal(expected, result.Output.Trim());
        }
        finally
        {
            File.Delete(file);
        }
    }

    // PLAN-002 L2 (ADR-065): the service account joins docker-users by default (it was opt-in through -EnableDocker,
    // so the installed agent never reached Docker Desktop); -NoDocker leaves it out, a PC without Docker Desktop has no
    // such group, and an account already listed by 'net localgroup' is not added twice. The review of PLAN-002: that
    // membership is administrator-equivalent, so an interactive install adds it only on an explicit yes to the warning
    // (anything else continues without Docker, as -NoDocker); -NonInteractive keeps the default for automated installs.
    [PlatformTheory("windows")]
    [InlineData("Alice", "-NonInteractive", null, "DOCKER_ADD")]
    [InlineData("Alice", null, "y", "DOCKER_ADD")]
    [InlineData("Alice", null, "Oui", "DOCKER_ADD")]
    [InlineData("Alice", null, "n", "DOCKER_DECLINED")]
    [InlineData("Alice", null, "maybe", "DOCKER_DECLINED")]
    [InlineData("Alice", null, null, "DOCKER_DECLINED")]
    [InlineData("Alice\nNT SERVICE\\AetheusAgent", null, null, "DOCKER_ALREADY_MEMBER")]
    [InlineData("GROUP-MISSING", null, null, "DOCKER_NO_GROUP")]
    [InlineData("Alice", "-NoDocker", null, "DOCKER_SKIPPED")]
    public async Task DockerAccess_IsAddedOnlyWhenAcknowledgedOrNonInteractive(
        string members, string? flag, string? answer, string expected)
    {
        var file = Path.Combine(Path.GetTempPath(), $"aetheus-docker-users-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(file, members, TestContext.Current.CancellationToken);
        try
        {
            List<string> arguments = ["-ClassifyDockerAccess", file];
            if (flag is not null)
                arguments.Add(flag);
            if (answer is not null)
                arguments.AddRange(["-DockerAnswer", answer]);
            var result = await RunScriptAsync([.. arguments]);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal(expected, result.Output.Trim());
        }
        finally
        {
            File.Delete(file);
        }
    }

    // O-16 (2026-12-04): every install ended with a lone "True" line. It was the transcript's own footer: the
    // elevated run ends with "exit", so PowerShell 5.1 closes the transcript by evaluating "$global:?". The caller
    // replays the installer's lines only, without the transcript header and footer.
    [PlatformFact("windows")]
    public async Task TranscriptReplay_PrintsTheInstallerLinesOnly()
    {
        var file = Path.Combine(Path.GetTempPath(), $"aetheus-transcript-{Guid.NewGuid():N}.log");
        await File.WriteAllLinesAsync(file,
        [
            "**********************",
            "Windows PowerShell transcript start",
            "PSVersion: 5.1.26100.10068",
            "**********************",
            "[INFO]  Starting service...",
            "[INFO]    Agent 'pc' registered successfully!",
            "PS>$global:?",
            "True",
            "**********************",
            "Windows PowerShell transcript end",
            "**********************"
        ], TestContext.Current.CancellationToken);
        try
        {
            var result = await RunScriptAsync("-ReplayTranscript", file);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal(
                ["[INFO]  Starting service...", "[INFO]    Agent 'pc' registered successfully!"],
                result.Output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries));
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static Task<(int ExitCode, string Output)> RunAsync(string installDir, string workDir) =>
        RunScriptAsync("-ValidatePathsOnly", "-InstallDir", installDir, "-WorkDir", workDir);

    private static async Task<(int ExitCode, string Output)> RunScriptAsync(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            WorkingDirectory = FindRepoRoot(),
            // Closed at once: a script that reached a prompt fails on end of input instead of waiting forever.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(Path.Combine(FindRepoRoot(), "deploy", "agent-installer", "install-agent-windows.ps1"));
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)!;
        process.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(1));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // A hook the script no longer knows runs the real installer; it must never be left behind.
            process.Kill(entireProcessTree: true);
            throw;
        }
        return (process.ExitCode, await stdout + await stderr);
    }

    private static string FindRepoRoot() => Aetheus.Agent.Core.Tests.RepositoryScan.Root;
}
