// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Runtime.Versioning;
using Aetheus.Tests.Shared;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// Runs the server functions of <c>scripts/aetheus-prod.ps1</c> (<c>scripts/aetheus-prod-servers.ps1</c>) in
/// PowerShell through <c>tests/fixtures/aetheus-prod-servers-harness.ps1</c>: the production API is an in-memory
/// double there that records every call, so nothing reaches a server and no PAT is involved. Covers the name
/// resolution of -Server, agent-update -WhatIf sending nothing, the refusal of an ambiguous, unknown or offline
/// server before any POST, the single-server POST (never update-all), and pipeline-runner: its refusal to turn off a
/// server an active run uses, and the state read back after the change.
/// </summary>
public sealed class AetheusProdServersScriptTests
{
    [PlatformTheory("windows")]
    [InlineData("vps-alpha", "5")]
    [InlineData("VPS-ALPHA", "5")]
    [InlineData("alpha.example.invalid", "5")]
    [InlineData("42", "42")]
    [SupportedOSPlatform("windows")]
    public async Task ResolveServer_MatchesIdNameOrHostname(string reference, string expectedId)
    {
        var output = await RunAsync($"resolve:{reference}");

        Assert.Contains($"RESOLVED: {expectedId}", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task AgentUpdate_RefusesAnAmbiguousNameBeforeAnyPost()
    {
        var output = await RunAsync("update:twin");

        Assert.Contains("OUTCOME: ArgumentException: Several servers are named 'twin': 7, 8. Pass the id.", output, StringComparison.Ordinal);
        Assert.Contains("POSTS: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task AgentUpdate_RefusesAnUnknownNameBeforeAnyPost()
    {
        var output = await RunAsync("update:nope:whatif");

        Assert.Contains("OUTCOME: ArgumentException: No readable server is named 'nope'.", output, StringComparison.Ordinal);
        Assert.Contains("POSTS: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task AgentUpdate_WhatIfPrintsTheRequestAndSendsNothing()
    {
        var output = await RunAsync("update:vps-alpha:whatif");

        Assert.Contains("OUT: WhatIf: would send POST /api/servers/5/agent/update (no body) for server 5 (vps-alpha); nothing sent.", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
        Assert.Contains("POSTS: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task AgentUpdate_PostsOnlyForTheResolvedServer()
    {
        var output = await RunAsync("update:vps-alpha");

        Assert.Contains("POSTS: 1 POST /api/servers/5/agent/update", output, StringComparison.Ordinal);
        Assert.Contains("OUT: POST /api/servers/5/agent/update -> outcome WaitingForIdle, request 91", output, StringComparison.Ordinal);
        Assert.DoesNotContain("update-all", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task AgentUpdate_RefusesAnOfflineServer()
    {
        var output = await RunAsync("update:sleepy");

        Assert.Contains("OUTCOME: AetheusApiException: server 9 (sleepy) is Offline", output, StringComparison.Ordinal);
        Assert.Contains("POSTS: 0", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData("busy", "An update is already in flight for server 10 (busy): request 90 WaitingForIdle")]
    [InlineData("current", "The agent of server 11 (current) already runs the latest release (1.7.22). Nothing sent.")]
    [SupportedOSPlatform("windows")]
    public async Task AgentUpdate_SendsNothingWhenAnUpdateIsInFlightOrNeeded(string server, string expected)
    {
        var output = await RunAsync($"update:{server}");

        Assert.Contains(expected, output, StringComparison.Ordinal);
        Assert.Contains("POSTS: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task AgentVersion_PrintsVersionLatestReleaseOsAndHeartbeat()
    {
        var output = await RunAsync("version:vps-alpha");

        Assert.Contains("OUT: Server 5 vps-alpha (alpha.example.invalid)  Online  Normal", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   OS: Ubuntu 24.04.4 LTS", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   agent: 1.7.21 (protocol 2)  latest release: 1.7.22  compatibility: UpdateRecommended", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   last heartbeat: 2026-12-13T10:00:00Z", output, StringComparison.Ordinal);
        Assert.Contains("POSTS: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task SshConfig_PrintsSettingsKeyCountsAndChangesFromOneGet()
    {
        var output = await RunAsync("ssh:5");

        Assert.Contains("OUT: Server 5 vps-alpha", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   PasswordAuthentication: no (source /etc/ssh/sshd_config.d/50-zz.conf:3), overridden in a Match block", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   PermitRootLogin: unknown (source unknown)", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   UnreadableFiles: /etc/ssh/sshd_config.d/90-zz-closed.conf", output, StringComparison.Ordinal);
        Assert.Contains("OUT:     root: Unreadable, keys unknown", output, StringComparison.Ordinal);
        Assert.Contains("OUT:     zz-login: Read, 1 key(s)", output, StringComparison.Ordinal);
        Assert.Contains("OUT:     2026-12-06T00:00:00Z Warning: zz change 6", output, StringComparison.Ordinal);
        Assert.DoesNotContain("zz change 1", output, StringComparison.Ordinal);
        Assert.DoesNotContain("zz-never-printed", output, StringComparison.Ordinal);
        Assert.Contains("APICALLS: GET /api/servers/5\n", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task SshConfig_SaysWhenNoReportIsStored()
    {
        var output = await RunAsync("ssh:11");

        Assert.Contains("OUT:   SSH: no report stored", output, StringComparison.Ordinal);
        Assert.DoesNotContain("PasswordAuthentication", output, StringComparison.Ordinal);
        Assert.Contains("POSTS: 0", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData("runner-show:vps-alpha", "OUT: Pipeline runner of server 5 (vps-alpha): enabled")]
    [InlineData("runner-disable:vps-alpha:whatif", "OUT: WhatIf: would send POST /api/servers/5/pipeline-runner {\"enabled\":false} for server 5 (vps-alpha); nothing sent.")]
    [InlineData("runner-enable:vps-alpha", "OUT: Already enabled. Nothing sent.")]
    [InlineData("runner-disable:busy", "OUTCOME: AetheusApiException: server 10 (busy) is used by active run(s) 640 demo-ci #12 (Running)")]
    [SupportedOSPlatform("windows")]
    public async Task PipelineRunner_SendsNothing(string scenario, string expected)
    {
        var output = await RunAsync(scenario);

        Assert.Contains(expected, output, StringComparison.Ordinal);
        Assert.Contains("POSTS: 0", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData("runner-disable:vps-alpha", "OUT: Pipeline runner of server 5 (vps-alpha): disabled (read back).", 5)]
    [InlineData("runner-enable:current", "OUT: Pipeline runner of server 11 (current): enabled (read back).", 11)]
    [InlineData("runner-disable:sleepy", "OUTCOME: AetheusApiException: server 9 (sleepy) reads 'enabled' after the change, expected 'disabled'.", 9)]
    [SupportedOSPlatform("windows")]
    public async Task PipelineRunner_ReadsTheStateBackAfterTheChange(string scenario, string expected, int serverId)
    {
        var output = await RunAsync(scenario);

        Assert.Contains(expected, output, StringComparison.Ordinal);
        Assert.Contains($"POSTS: 1 POST /api/servers/{serverId}/pipeline-runner", output, StringComparison.Ordinal);
    }

    [Fact]
    public void ServerScript_NeverCallsUpdateAll_AndTheMainScriptDocumentsBothCommands()
    {
        var root = FindRepositoryRoot();
        var servers = File.ReadAllText(Path.Combine(root, "scripts", "aetheus-prod-servers.ps1"));
        var main = File.ReadAllText(Path.Combine(root, "scripts", "aetheus-prod.ps1"));

        Assert.DoesNotContain(servers.Split('\n'), line =>
            line.Contains("Invoke-AetheusApi", StringComparison.Ordinal) && line.Contains("update-all", StringComparison.Ordinal));
        Assert.Contains("agent-version [-Server <id|name>]", main, StringComparison.Ordinal);
        Assert.Contains("agent-update -Server <id|name> [-WhatIf]", main, StringComparison.Ordinal);
        Assert.Contains("'agent-version', 'agent-update'", main, StringComparison.Ordinal);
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
                     Path.Combine(root, "tests", "fixtures", "aetheus-prod-servers-harness.ps1"),
                     "-Scenario", scenario,
                     "-ServersScript", Path.Combine(root, "scripts", "aetheus-prod-servers.ps1")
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
