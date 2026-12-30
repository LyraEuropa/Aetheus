// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Runtime.Versioning;
using Aetheus.Tests.Shared;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// Runs the <c>logs</c> command of <c>scripts/aetheus-prod.ps1</c> (<c>scripts/aetheus-prod-logs.ps1</c>) in PowerShell
/// through <c>tests/fixtures/aetheus-prod-logs-harness.ps1</c>: the production API is an in-memory double there that
/// records every call, so nothing reaches a server and no PAT is involved. D18-wc18: status shows the log of the failed
/// steps only, and the empty Windows coverage was written by successful steps; logs reads any step, read only.
/// </summary>
public sealed class AetheusProdLogsScriptTests
{
    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Logs_ShowsTheLogOfTheMatchingSuccessfulStep_AndNamesNoOther()
    {
        var output = await RunAsync("one-step");

        Assert.Contains("OUT: Run 5403  oe-mail-ci #3  Success", output, StringComparison.Ordinal);
        Assert.Contains("OUT: Step: Build / Run project CI commands (Windows)  Success (exit 0) on DESKTOP, task 62279: last 2 log line(s), times in UTC", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   | 2026-12-29 22:00:01.500 UTC | task 62279 line 2", output, StringComparison.Ordinal);
        Assert.Contains("GET /api/logs/task/62279?maxLines=2", output, StringComparison.Ordinal);
        Assert.DoesNotContain("62280", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Logs_WithoutStep_ShowsEveryStep_AndOneWithoutTaskHasNoLog()
    {
        var output = await RunAsync("all-steps");

        Assert.Contains("OUT: Step: Build / Run project CI commands  Skipped, no task: no log.", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   | 2026-12-29 21:59:58.123 UTC | task 62279 line 1", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   | 2026-12-29 21:59:58.123 UTC | task 62280 line 1", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData("no-match", "no step of run 5403 matches 'nothing like this'.")]
    [InlineData("no-run", "logs needs -Run <id>.")]
    [SupportedOSPlatform("windows")]
    public async Task Logs_RefusesAWrongArgument(string scenario, string reason)
    {
        var output = await RunAsync(scenario);

        Assert.Contains($"OUTCOME: ArgumentException: {reason}", output, StringComparison.Ordinal);
        Assert.DoesNotContain("/api/logs/", output, StringComparison.Ordinal);
    }

    [Fact]
    public void MainScript_DocumentsAndDispatchesTheLogsCommand()
    {
        var main = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "scripts", "aetheus-prod.ps1"));

        Assert.Contains("logs -Run <id> [-Step text] [-LogLines N]", main, StringComparison.Ordinal);
        Assert.Contains("'run', 'status', 'logs', 'approvals'", main, StringComparison.Ordinal);
        Assert.Contains("'logs' { Show-StepLog }", main, StringComparison.Ordinal);
        Assert.Contains(". (Join-Path $PSScriptRoot 'aetheus-prod-logs.ps1')", main, StringComparison.Ordinal);
    }

    private static async Task<string> RunAsync(string scenario)
    {
        var root = FindRepositoryRoot();
        var startInfo = new ProcessStartInfo("pwsh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[]
                 {
                     "-NoLogo", "-NoProfile", "-NonInteractive", "-File",
                     Path.Combine(root, "tests", "fixtures", "aetheus-prod-logs-harness.ps1"),
                     "-Scenario", scenario,
                     "-LogsScript", Path.Combine(root, "scripts", "aetheus-prod-logs.ps1")
                 })
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        var output = (await stdout + await stderr).Replace("\r", string.Empty, StringComparison.Ordinal);
        Assert.True(process.ExitCode == 0, $"harness exit code {process.ExitCode}:\n{output}");
        return output;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "global.json")))
            directory = directory.Parent;
        Assert.True(directory is not null, "No global.json found above the test binaries.");
        return directory!.FullName;
    }
}
