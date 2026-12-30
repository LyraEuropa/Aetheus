// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Runtime.Versioning;
using Aetheus.Tests.Shared;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// D18-RYUK: a local test run of the launcher (<c>ylaunch -t</c>, <c>-ti</c>, <c>-ta</c>, <c>-c</c>) behaves like a pipeline test
/// step: Ryuk (privileged, Docker socket mounted: the Sec-Audit alert of 2026-12-18) is disabled, the run's Testcontainers
/// containers carry a unique run label and are removed by it when the run ends. The scope's script is read, and its
/// pure selection of the stale containers is run in PowerShell without Docker.
/// </summary>
public sealed class LauncherTestcontainersRunScopeTests
{
    private static string Read(params string[] path) =>
        File.ReadAllText(Path.Combine([RepositoryScan.Root, .. path])).Replace("\r\n", "\n", StringComparison.Ordinal);

    [Fact]
    public void TheLauncher_RunsEveryTestSuiteInsideTheRunScope_AndRemovesItsContainersOnEveryPath()
    {
        var core = Read("scripts", "launch-core.ps1");
        var scope = Read("scripts", "testcontainers-run-scope.ps1");

        Assert.Contains("testcontainers-run-scope.ps1", core, StringComparison.Ordinal);
        var start = core.IndexOf("$testcontainersScope = Start-TestcontainersRunScope", StringComparison.Ordinal);
        Assert.True(start >= 0, "The launcher must start the Testcontainers run scope before its test suites.");
        var block = core[start..];
        var invoke = block.IndexOf("Invoke-TestSuites -Suites", StringComparison.Ordinal);
        var finallyStop = block.IndexOf("} finally {\n        Stop-TestcontainersRunScope $testcontainersScope", StringComparison.Ordinal);
        Assert.True(invoke > 0 && finallyStop > invoke, "The suites must run in a try whose finally stops the scope.");

        Assert.Contains("$env:TESTCONTAINERS_RYUK_DISABLED = \"true\"", scope, StringComparison.Ordinal);
        Assert.Contains("$env:AETHEUS_TESTCONTAINERS_RUN", scope, StringComparison.Ordinal);
        Assert.Contains("$env:AETHEUS_TESTCONTAINERS_STARTED_AT", scope, StringComparison.Ordinal);
        // The variables and labels are the ones the integration tests and the pipeline scope already use.
        var testSource = Read("tests", "Aetheus.Back.IntegrationTests", "SharedPostgresContainer.cs");
        Assert.Contains("AETHEUS_TESTCONTAINERS_RUN", testSource, StringComparison.Ordinal);
        Assert.Contains("\"aetheus.testcontainers.run\"", testSource, StringComparison.Ordinal);
        Assert.Contains("aetheus.testcontainers.run", scope, StringComparison.Ordinal);
        Assert.Contains("aetheus.testcontainers.started-at", scope, StringComparison.Ordinal);
    }

    [Fact]
    public void TheCleanup_OnlyEverSelectsContainersByOurLabels_NeverByNameOrPattern()
    {
        var scope = Read("scripts", "testcontainers-run-scope.ps1");

        Assert.Equal(2, CountOccurrences(scope, "& docker ps"));
        Assert.Equal(2, CountOccurrences(scope, "--filter \"label=org.testcontainers=true\""));
        Assert.DoesNotContain("--filter \"name=", scope, StringComparison.Ordinal);
        Assert.DoesNotContain("prune", scope, StringComparison.Ordinal);
        Assert.DoesNotContain("docker rm -f -v $", scope, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task TheStaleSelection_KeepsTheRecentAndTheUnlabelledRows_AndSelectsOnlyTheOldOnes()
    {
        var script = Path.Combine(RepositoryScan.Root, "scripts", "testcontainers-run-scope.ps1");
        var (exitCode, output) = await RunPwshAsync($$"""
            $ErrorActionPreference = 'Stop'
            . '{{script}}'
            $rows = @('zzold1 1000', 'zzold2 2999', 'zzedge 3000', 'zzrecent 9000', 'zznolabel', 'zzjunk abc', 'zzempty ')
            'SELECTED: ' + ((Select-StaleTestcontainerIds $rows 3000) -join ',')
            """);

        Assert.Equal(0, exitCode);
        Assert.Contains("SELECTED: zzold1,zzold2", output, StringComparison.Ordinal);
        Assert.DoesNotContain("zzedge", output, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal); index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    private static async Task<(int ExitCode, string Output)> RunPwshAsync(string script)
    {
        var startInfo = new ProcessStartInfo("pwsh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script })
            startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        var output = (await stdout + await stderr).Replace("\r", string.Empty, StringComparison.Ordinal);
        return (process.ExitCode, output);
    }
}
