// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Runtime.Versioning;
using Aetheus.Tests.Shared;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// Runs the <c>provision</c> command of <c>scripts/aetheus-prod.ps1</c> (<c>scripts/aetheus-prod-provision.ps1</c>) in
/// PowerShell through <c>tests/fixtures/aetheus-prod-provision-harness.ps1</c>: the production API is an in-memory
/// double there that records every call, so nothing reaches a server and no PAT is involved. Covers the dry run
/// sending no POST, the apply sending one body-less-of-values POST to provision-unmet, the re-read of what remains,
/// no value ever printed, and the honest failure when something stays missing.
/// </summary>
public sealed class AetheusProdProvisionScriptTests
{
    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task DryRun_ListsTheMissingNamesAndSendsNoPost()
    {
        var output = await RunAsync("dry");

        Assert.Contains("OUT: Project 44 'Harness': 2 missing library/vault (names only):", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   library  harness.qa  (required by: harness-qa)", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   vault    harness.qa  (required by: harness-qa, harness-deploy)", output, StringComparison.Ordinal);
        Assert.Contains("OUT: Dry run: nothing created.", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
        Assert.Contains("POSTS: 0", output, StringComparison.Ordinal);
        Assert.Contains("APICALLS: GET /api/pipelines/setup/unmet?projectId=44\n", output + "\n", StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Apply_PostsOnceToProvisionUnmet_PrintsNamesOnly_AndRereadsWhatRemains()
    {
        var output = await RunAsync("apply");

        Assert.Contains("POSTS: 1 POST /api/pipelines/setup/provision-unmet?projectId=44 body={}", output, StringComparison.Ordinal);
        Assert.Contains("OUT: Created: 1 library(ies), 1 vault(s).", output, StringComparison.Ordinal);
        Assert.Contains("keys: QA_URL, QA_PORT", output, StringComparison.Ordinal);
        Assert.Contains("filled by the server: QA_PASSWORD", output, StringComparison.Ordinal);
        Assert.Contains("OUT: Remaining: nothing", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
        Assert.DoesNotContain("DECOY-SECRET-VALUE", output, StringComparison.Ordinal);
        Assert.Contains("APICALLS: GET /api/pipelines/setup/unmet?projectId=44 | POST /api/pipelines/setup/provision-unmet?projectId=44 body={} | GET /api/pipelines/setup/unmet?projectId=44", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Apply_FailsHonestlyWhenSomethingStaysMissing()
    {
        var output = await RunAsync("apply-stuck");

        Assert.Contains("OUT: Remaining: 2 still missing:", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: AetheusApiException: provision of project 44 left 2 library/vault still missing.", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Apply_WithNothingMissingSendsNoPost()
    {
        var output = await RunAsync("none-apply");

        Assert.Contains("OUT: Project 44 'Harness': no library or vault is missing.", output, StringComparison.Ordinal);
        Assert.Contains("POSTS: 0", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [Fact]
    public void MainScript_DocumentsAndDispatchesProvision()
    {
        var root = FindRepositoryRoot();
        var main = File.ReadAllText(Path.Combine(root, "scripts", "aetheus-prod.ps1"));

        Assert.Contains("provision -Project <id|name> [-Apply]", main, StringComparison.Ordinal);
        Assert.Contains("'project-discovery', 'provision')", main, StringComparison.Ordinal);
        Assert.Contains("'provision' { Invoke-Provision }", main, StringComparison.Ordinal);
        Assert.Contains("[switch]$Apply", main, StringComparison.Ordinal);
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
                     Path.Combine(root, "tests", "fixtures", "aetheus-prod-provision-harness.ps1"),
                     "-Scenario", scenario,
                     "-ProvisionScript", Path.Combine(root, "scripts", "aetheus-prod-provision.ps1")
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
