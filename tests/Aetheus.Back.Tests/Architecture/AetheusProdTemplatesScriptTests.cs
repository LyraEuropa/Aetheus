// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Runtime.Versioning;
using Aetheus.Tests.Shared;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// Runs the <c>template-versions</c> and <c>pipeline-pin</c> commands of <c>scripts/aetheus-prod.ps1</c>
/// (<c>scripts/aetheus-prod-templates.ps1</c>) in PowerShell through <c>tests/fixtures/aetheus-prod-templates-harness.ps1</c>:
/// the production API is an in-memory double there that records every call, so nothing reaches a server and no PAT is
/// involved. Covers the read of the published versions and of the text a version holds, the one-line diff, -PlanOnly
/// writing nothing, the single PUT that keeps every setting and changes only the pin, and every refusal (repo-backed,
/// imported, written to a repository, orphaned overrides, no or several pins, changed since read) sending no write.
/// </summary>
public sealed class AetheusProdTemplatesScriptTests
{
    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task TemplateVersions_ListsVersionsAndFindsTheTextInTheLatest()
    {
        var output = await RunAsync("versions");

        Assert.Contains("OUT: Template 19 'application-quality' (shared delivery template): latest version 39", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   v38 ", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   v39 contains 'lines-valid': 1 line(s)", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task TemplateVersions_ReportsAnOlderVersionWithoutTheText()
    {
        var output = await RunAsync("versions-old");

        Assert.Contains("OUT:   v37 contains 'lines-valid': 0 line(s)", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task PipelinePin_PlanOnlyShowsOneChangedLineAndWritesNothing()
    {
        var output = await RunAsync("pin-plan");

        Assert.Contains("OUT:   - extends: 'application-quality@37'  # pinned", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   + extends: 'application-quality@39'  # pinned", output, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(output, "OUT:   line "));
        Assert.Contains("OUT: PlanOnly: nothing written.", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task PipelinePin_SavesOncePreservingEverythingButThePin()
    {
        var output = await RunAsync("pin-apply");

        Assert.Contains("WRITES: 1 PUT /api/Pipelines/360", output, StringComparison.Ordinal);
        Assert.Contains("SAVED-YAML: name: 'oe-mail-quality'|extends: 'application-quality@39'  # pinned|stages: []|", output, StringComparison.Ordinal);
        Assert.Contains("SAVED-FIELDS: name=oe-mail-quality projectId=12 description=d", output, StringComparison.Ordinal);
        Assert.Contains("OUT: Saved: pipeline 360 now extends application-quality@39 (read back from the stored definition).", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData("pin-repo-backed", "is repo-backed")]
    [InlineData("pin-imported", "is imported read-only")]
    [InlineData("pin-source-repo", "is not stored only")]
    [InlineData("pin-orphans", "orphans 1 override(s)")]
    [InlineData("pin-changed", "changed since it was read")]
    [InlineData("pin-twice", "has 2 'extends: application-quality@N' line(s)")]
    [InlineData("pin-none", "has 0 'extends: application-quality@N' line(s)")]
    [InlineData("pin-other-template", "has 0 'extends: application-quality@N' line(s)")]
    [SupportedOSPlatform("windows")]
    public async Task PipelinePin_RefusesWithoutAnyWrite(string scenario, string reason)
    {
        var output = await RunAsync(scenario);

        Assert.Contains(reason, output, StringComparison.Ordinal);
        Assert.DoesNotContain("OUTCOME: completed", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task PipelinePin_AlreadyOnTheVersionWritesNothing()
    {
        var output = await RunAsync("pin-already");

        Assert.Contains("OUT: Already pinned on application-quality@39: nothing to change.", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);
    }

    [Fact]
    public void MainScript_DocumentsAndDispatchesTheTemplateCommands()
    {
        var root = FindRepositoryRoot();
        var main = File.ReadAllText(Path.Combine(root, "scripts", "aetheus-prod.ps1"));

        Assert.Contains("pipeline-pin -Pipeline <id|name> -Template <name> -Version N [-PlanOnly]", main, StringComparison.Ordinal);
        Assert.Contains("'template-versions', 'pipeline-pin', 'route-list'", main, StringComparison.Ordinal);
        Assert.Contains("'template-versions' { Show-TemplateVersion }", main, StringComparison.Ordinal);
        Assert.Contains("'pipeline-pin' { Invoke-PipelinePin }", main, StringComparison.Ordinal);
        Assert.Contains("aetheus-prod-templates.ps1", main, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal); index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
            count++;
        return count;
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
                     Path.Combine(root, "tests", "fixtures", "aetheus-prod-templates-harness.ps1"),
                     "-Scenario", scenario,
                     "-TemplatesScript", Path.Combine(root, "scripts", "aetheus-prod-templates.ps1")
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
