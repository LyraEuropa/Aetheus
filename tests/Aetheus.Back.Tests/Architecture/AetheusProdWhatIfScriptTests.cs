// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Runtime.Versioning;
using Aetheus.Tests.Shared;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// <c>-WhatIf</c> of <c>scripts/aetheus-prod.ps1</c>, through <c>tests/fixtures/aetheus-prod-whatif-harness.ps1</c>: the real
/// main script, against an HTTP server on localhost that records every request, with a made-up token. A29-4d:
/// <c>run -WhatIf</c> really launched the pipeline. The plan each other command prints is in the tests of its own file.
/// </summary>
public sealed class AetheusProdWhatIfScriptTests
{
    /// <summary>The commands that take <c>-WhatIf</c>. Adding one here means its own test proves that it sends nothing.</summary>
    private static readonly string[] CommandsWithWhatIf =
    [
        "agent-update", "app-rename", "finding-accept", "library-rename", "library-set", "pipeline-rename", "pipeline-runner",
        "pipeline-source", "project-nuget", "project-rename", "release-status", "repo-create", "repo-detach", "repo-push",
        "repo-repoint", "route-retire", "run", "vault-rename"
    ];

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Run_WhatIf_PrintsTheLaunchAndSendsNoPost()
    {
        var lines = await RunAsync("run");

        Assert.Contains("OUT: Pipeline 12 'zz-candidate' of project 'zz-project'", lines);
        Assert.Contains("OUT:   branch: main", lines);
        Assert.Contains("OUT:   parameter agentOs = linux", lines);
        Assert.Contains("OUT:   parameter note = a b", lines);
        Assert.Contains("OUT:   gate override: asked", lines);
        Assert.Contains("OUT:   Blocking NoDockerRunner: docker", lines);
        Assert.Contains("OUT: WhatIf: POST /api/Pipelines/12/run not sent, nothing launched.", lines);
        Assert.Contains("EXIT: 0", lines);
        Assert.Equal(3, lines.Count(line => line.StartsWith("REQUEST: GET ", StringComparison.Ordinal)));
        Assert.DoesNotContain(lines, IsWrite);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Run_WithoutWhatIf_StillLaunches()
    {
        var lines = await RunAsync("run-real");

        Assert.Contains("REQUEST: POST /api/Pipelines/12/run", lines);
        Assert.Contains("OUT: Run id: 900", lines);
        Assert.Contains("EXIT: 0", lines);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task EveryCommand_TakesWhatIfOrRefusesItBeforeAnyRequest()
    {
        var lines = await RunAsync("commands");

        var commands = lines.Where(line => line.StartsWith("COMMAND: ", StringComparison.Ordinal)).ToList();
        Assert.True(commands.Count > CommandsWithWhatIf.Length, string.Join('\n', lines));
        Assert.Equal(CommandsWithWhatIf,
            commands.Where(line => line.Contains(" accepted, ", StringComparison.Ordinal)).Select(line => line.Split(' ')[1]).Order(StringComparer.Ordinal));
        Assert.All(commands.Where(line => !line.Contains(" accepted, ", StringComparison.Ordinal)),
            line => Assert.EndsWith(" refused, 0 request(s)", line, StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.StartsWith("WRITE: ", StringComparison.Ordinal));
    }

    /// <summary>A new writing command that forgets <c>-WhatIf</c>: refused when it is not on the list, stopped at the request
    /// when it is there by mistake. Without the option, the same command does write.</summary>
    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task ANewWritingCommandThatIgnoresWhatIf_SendsNothing()
    {
        var cases = string.Join('\n', await RunAsync("new-command")).Split("CASE: ");

        Assert.Contains("REQUEST: POST /api/Pipelines/12/run", Assert.Single(cases, text => text.StartsWith("real", StringComparison.Ordinal)), StringComparison.Ordinal);
        var unlisted = Assert.Single(cases, text => text.StartsWith("unlisted", StringComparison.Ordinal));
        Assert.DoesNotContain("REQUEST:", unlisted, StringComparison.Ordinal);
        Assert.Contains("zz-write does not take -WhatIf: nothing was sent.", unlisted, StringComparison.Ordinal);
        Assert.Contains("EXIT: 2", unlisted, StringComparison.Ordinal);
        var listed = Assert.Single(cases, text => text.StartsWith("listed", StringComparison.Ordinal));
        Assert.DoesNotContain("REQUEST:", listed, StringComparison.Ordinal);
        Assert.Contains("POST /api/Pipelines/12/run not sent: zz-write was called with -WhatIf", listed, StringComparison.Ordinal);
        Assert.Contains("EXIT: 1", listed, StringComparison.Ordinal);
    }

    /// <summary>The two guarded ways out are <c>Invoke-AetheusApi</c> and <c>Invoke-Git</c>; the others only read (health probes,
    /// <c>git ls-remote</c>, <c>git for-each-ref</c>). A new function that calls the network by itself escapes the guard.</summary>
    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task NoOtherFunctionReachesTheNetworkByItself()
    {
        var lines = await RunAsync("senders");

        Assert.Equal(
            [
                "SENDER: Get-RemoteHead git", "SENDER: Invoke-AetheusApi Invoke-WebRequest", "SENDER: Invoke-Git git",
                "SENDER: Invoke-Health Invoke-WebRequest", "SENDER: Invoke-RepositoryPush git", "SENDER: Invoke-RepositoryPush git",
                "SENDER: Write-RepositoryPushPlan git"
            ],
            lines.Where(line => line.StartsWith("SENDER: ", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
    }

    private static bool IsWrite(string line) =>
        line.StartsWith("REQUEST: ", StringComparison.Ordinal) && !line.StartsWith("REQUEST: GET ", StringComparison.Ordinal);

    private static async Task<string[]> RunAsync(string scenario)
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
                     Path.Combine(root, "tests", "fixtures", "aetheus-prod-whatif-harness.ps1"),
                     "-Scenario", scenario,
                     "-MainScript", Path.Combine(root, "scripts", "aetheus-prod.ps1")
                 })
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        var output = (await stdout + await stderr).Replace("\r", string.Empty, StringComparison.Ordinal);
        Assert.True(process.ExitCode == 0, $"harness exit code {process.ExitCode}:\n{output}");
        return output.Split('\n');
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
