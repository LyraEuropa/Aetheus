// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Runtime.Versioning;
using Aetheus.Tests.Shared;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// Runs <c>watch -AutoApprove</c> and <c>status</c> of <c>scripts/aetheus-prod.ps1</c> through
/// <c>tests/fixtures/aetheus-prod-watch-harness.ps1</c>, whose API is in memory. PIPE-28: a run whose tests failed ends
/// Success graded F, so the script must say it and never approve the deployment of such a version by itself.
/// </summary>
public sealed class AetheusProdWatchScriptTests
{
    /// <summary>Whatever the project and the name of its approval stage, only the Gate's verdict counts, and one that is
    /// missing or unknown is a refusal.</summary>
    [PlatformTheory("windows")]
    [InlineData("project-f", "the Gate verdict on its release is rejected, grade F")]
    [InlineData("project-rejected-graded-c", "the Gate verdict on its release is rejected, grade C")]
    [InlineData("project-accepted-graded-f", "the Gate verdict on its release is accepted, grade F")]
    [InlineData("project-unqualified", "the Gate verdict on its release is unqualified, grade none")]
    [InlineData("project-unknown", "the Gate verdict on its release is unknown, grade unknown")]
    [InlineData("project-no-verdict", "the Gate verdict on its release is unknown, grade unknown")]
    [InlineData("project-no-variables", "its release c-abc is not accepted by the Gate")]
    [InlineData("project-refused-since", "its release c-abc is not accepted by the Gate (deployable 'False', grade 'F')")]
    [InlineData("aetheus-f", "the Gate verdict on its release is rejected, grade F")]
    [InlineData("release-fast-red", "the run's own step Tests / Unit tests refuses what it built")]
    [SupportedOSPlatform("windows")]
    public async Task Watch_NeverApprovesByItself_AVersionTheGateDidNotAccept(string scenario, string reason)
    {
        var output = await RunAsync(scenario);

        Assert.Contains("is NOT approved automatically: " + reason, output, StringComparison.Ordinal);
        Assert.DoesNotContain("WRITE:", output, StringComparison.Ordinal);
    }

    /// <summary>The Confirm stage of a refused version follows a person's approval in the same run, and nothing else: neither
    /// watch's own approval, nor an agent's, nor a refusal.</summary>
    [PlatformTheory("windows")]
    [InlineData("confirm-f")]
    [InlineData("confirm-f-approved-by-watch")]
    [InlineData("confirm-f-approved-by-agent")]
    [InlineData("confirm-f-refused-by-person")]
    [SupportedOSPlatform("windows")]
    public async Task Watch_NeverConfirmsARefusedVersion_NobodyApproved(string scenario)
    {
        var output = await RunAsync(scenario);

        Assert.Contains("stage Confirm) is NOT approved automatically", output, StringComparison.Ordinal);
        Assert.DoesNotContain("WRITE:", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData("project-accepted")]
    [InlineData("confirm")]
    [InlineData("confirm-f-approved-by-person")]
    [InlineData("release-fast")]
    [SupportedOSPlatform("windows")]
    public async Task Watch_StillApprovesAnAcceptedVersion_AndWhatAPersonDecided(string scenario)
    {
        var output = await RunAsync(scenario);

        Assert.Contains("WRITE: POST /api/pipelines/approvals/77/decide", output, StringComparison.Ordinal);
        Assert.Contains("FINAL Success: ", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Watch_EndsWithCode5_WhenTheRunSucceededWithARefusedResult()
    {
        var output = await RunAsync("refused", exitCode: 5);

        Assert.Contains("FINAL Success with a refused result", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Status_PrintsWhyALaunchWasRefused()
    {
        var output = await RunAsync("status");

        Assert.Contains("warning: Version 1.0.5 is already published.", output, StringComparison.Ordinal);
        // The approvals of a run are on their own route: the run answers with none.
        Assert.Contains("Pending approval 77: stage Approve the production deployment", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Status_NamesTheFailedTests_OnceAndTwentyAtMost()
    {
        var output = await RunAsync("status-red");

        var line = Assert.Single(output.Split('\n'), text => text.StartsWith("  failed tests: ", StringComparison.Ordinal));
        Assert.StartsWith("  failed tests: Zz.Unit.IsRed, Zz.Unit.IsRedToo, Zz.Bulk.Test1, ", line, StringComparison.Ordinal);
        // 21 names, of which 20 are shown, and the 4 the suite itself had left out.
        Assert.EndsWith("Zz.Bulk.Test18, +5 more", line, StringComparison.Ordinal);
        Assert.DoesNotContain("Zz.Stale.WasRed", output, StringComparison.Ordinal);
    }

    private static async Task<string> RunAsync(string scenario, int exitCode = 0)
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
                     Path.Combine(root, "tests", "fixtures", "aetheus-prod-watch-harness.ps1"),
                     "-Scenario", scenario,
                     "-MainScript", Path.Combine(root, "scripts", "aetheus-prod.ps1")
                 })
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        var output = (await stdout + await stderr).Replace("\r", string.Empty, StringComparison.Ordinal);
        Assert.True(process.ExitCode == exitCode, $"harness exit code {process.ExitCode}:\n{output}");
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
