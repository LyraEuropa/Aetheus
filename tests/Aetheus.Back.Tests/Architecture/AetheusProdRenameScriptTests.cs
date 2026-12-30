// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Runtime.Versioning;
using Aetheus.Shared.Components.Pipelines;
using Aetheus.Shared.Components.Projects;
using Aetheus.Tests.Shared;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// Runs the rename commands of <c>scripts/aetheus-prod.ps1</c> (<c>scripts/aetheus-prod-rename.ps1</c>) in PowerShell
/// through <c>tests/fixtures/aetheus-prod-rename-harness.ps1</c>, whose in-memory API applies a PUT as the server does:
/// every field of the request replaces the stored one, a field left out becomes null. So a field the script forgets is a
/// lost field, and <see cref="Rename_ChangesTheNameAndNothingElse"/> fails. Nothing reaches a server and no PAT is involved.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AetheusProdRenameScriptTests
{
    [PlatformTheory("windows")]
    [InlineData("project", "/api/Projects/30", "lastRunStatus,name,updatedAt")]
    [InlineData("pipeline", "/api/Pipelines/241", "lastRunStatus,name,updatedAt")]
    [InlineData("pipeline-taken-by-environment", "/api/Pipelines/241", "lastRunStatus,name,updatedAt")]
    [InlineData("library", "/api/variable-libraries/62", "name")]
    [InlineData("vault", "/api/vaults/52", "name")]
    [InlineData("app", "/api/AppMonitoring/apps/10", "name")]
    public async Task Rename_ChangesTheNameAndNothingElse(string scenario, string path, string changedFields)
    {
        var output = await RunAsync(scenario);

        Assert.Contains($"WRITES: 1 PUT {path}\n", output, StringComparison.Ordinal);
        Assert.Contains($"STORED: {path} changed: {changedFields}\n", output, StringComparison.Ordinal);
        Assert.Contains("OUT: Read back: ", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData("project-whatif", "OUT: Project 30: name 'OE' -> 'LE'")]
    [InlineData("pipeline-whatif", "OUT: Pipeline 241 (project 'OE'): name 'oe-candidate' -> 'le-candidate'")]
    [InlineData("pipeline-references-whatif", "OUT:   +   - pipeline: le-deploy-prod")]
    [InlineData("library-whatif", "OUT: library 62 (project 'OE'): name 'oe.prod' -> 'le.prod'")]
    [InlineData("vault-whatif", "OUT: vault 52 (project 'OE'): name 'oe.prod' -> 'le.prod'")]
    [InlineData("app-whatif", "OUT: Supervised application 10 (project 'LE'): name 'OE' -> 'LE'")]
    public async Task WhatIf_PrintsTheChangeAndSendsNothing(string scenario, string line)
    {
        var output = await RunAsync(scenario);

        Assert.Contains(line, output, StringComparison.Ordinal);
        Assert.Contains("not sent; fields it would change: name", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);
        Assert.DoesNotContain("STORED:", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData("project-taken", "ArgumentException: A project named 'atlas' already exists (id 31)")]
    [InlineData("project-unknown", "ArgumentException: No project has the id 999")]
    [InlineData("project-missing-field", "does not return artifactLatestRetentionDays, which the PUT would overwrite")]
    [InlineData("project-changed", "changed since it was read (description)")]
    [InlineData("pipeline-taken", "ArgumentException: A pipeline named 'OE-CI' already exists in project 30 (id 238)")]
    [InlineData("pipeline-unknown", "ArgumentException: No pipeline has the id 999")]
    [InlineData("pipeline-imported", "is imported read-only")]
    [InlineData("pipeline-repo-backed", "add -Rename oe-candidate=le-candidate")]
    [InlineData("library-taken", "ArgumentException: A library named 'le.qa' already exists")]
    [InlineData("vault-analytics", "holds the analytics key of a monitored application")]
    [InlineData("app-unknown", "ArgumentException: No supervised application has the id 999")]
    public async Task Rename_RefusesWithoutAnyWrite(string scenario, string reason)
    {
        var output = await RunAsync(scenario);

        Assert.Contains(reason, output, StringComparison.Ordinal);
        Assert.DoesNotContain("OUTCOME: completed", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData("project-server-loses-field", "artifactRetentionDays", "14 -> null")]
    [InlineData("pipeline-server-loses-field", "sourceRepositoryId", "28 -> null")]
    public async Task Rename_AFieldLostByTheServerIsAFailureThatNamesIt(string scenario, string field, string values)
    {
        var output = await RunAsync(scenario);

        Assert.Contains($"OUT:   differs: {field}: {values}", output, StringComparison.Ordinal);
        Assert.Contains($"was saved, but {field} changed with it", output, StringComparison.Ordinal);
        Assert.DoesNotContain("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    public async Task PipelineRename_RewritesWholeNamesOnly_AndKeepsTheRestOfTheDefinition()
    {
        var output = await RunAsync("pipeline-references");

        Assert.Contains(
            "SENT-YAML: name: 'le-candidate'|source_branch: main|triggers:|  schedule:|    - cron: '0 3 * * *'|on_success:|"
            + "  - pipeline: le-deploy-prod|variables:|  CI: \"le-ci\"|  WINDOWS: \"oe-ci-windows\"|  APPLICATION_PREFIX: \"oe\"|",
            output, StringComparison.Ordinal);
        Assert.Contains("STORED: /api/Pipelines/241 changed: lastRunStatus,name,updatedAt,yamlDefinition\n", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    public async Task PipelineRename_RepositoryBackedWithItsOwnNameRewritten_IsSaved()
    {
        var output = await RunAsync("pipeline-repo-renamed");

        Assert.Contains("the save commits the renamed file there", output, StringComparison.Ordinal);
        Assert.Contains("SENT-YAML: name: 'le-candidate'|", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    public async Task ProjectRename_ListsTheLibrariesAndVaultsFoundByTheSlug()
    {
        var output = await RunAsync("project-whatif");

        Assert.Contains("OUT: Slug: oe -> le.", output, StringComparison.Ordinal);
        Assert.Contains("library-rename -Library 62 -Name le.prod", output, StringComparison.Ordinal);
        Assert.Contains("vault-rename -Vault 52 -Name le.prod", output, StringComparison.Ordinal);
        Assert.Contains("keep    vault 53 'oe.analytics' (its name is stored on the monitored application)", output, StringComparison.Ordinal);
        Assert.Contains("keep    vault 60 'mail'", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    public async Task ProjectRename_ToItsOwnNameWritesNothing()
    {
        var output = await RunAsync("project-same");

        Assert.Contains("is already named 'OE': nothing to change", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0", output, StringComparison.Ordinal);
    }

    /// <summary>The PUT replaces the whole object: a property added to a request and not to the script would be reset by the
    /// next rename. The script's lists are compared with the real request types. <c>ConfirmedRepositoryYamlSha256</c> is no
    /// setting: it is the caller's consent to overwrite a repository file, which the script never gives (the API answers 409).</summary>
    [Theory]
    [InlineData("Projects", typeof(UpdateProjectRequest))]
    [InlineData("Pipelines", typeof(UpdatePipelineRequest))]
    public void Script_SendsEveryFieldOfTheRequest(string resource, Type request)
    {
        var script = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "scripts", "aetheus-prod-rename.ps1"));
        var start = script.IndexOf($"Path = '/api/{resource}'", StringComparison.Ordinal);
        Assert.True(start > 0, $"No target {resource} in the script.");
        var list = script[start..script.IndexOf(')', start)];

        var missing = request.GetProperties()
            .Where(property => property.Name != nameof(UpdatePipelineRequest.ConfirmedRepositoryYamlSha256))
            .Select(property => char.ToLowerInvariant(property.Name[0]) + property.Name[1..])
            .Where(name => !list.Contains($"'{name}'", StringComparison.Ordinal));

        Assert.Empty(missing);
    }

    [Fact]
    public void MainScript_DocumentsAndDispatchesTheRenameCommands()
    {
        var main = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "scripts", "aetheus-prod.ps1"));

        Assert.Contains("project-rename -Project <id> -Name <new> [-WhatIf]", main, StringComparison.Ordinal);
        Assert.Contains("pipeline-rename -Pipeline <id> -Name <new> [-Rename old=new,old2=new2] [-WhatIf]", main, StringComparison.Ordinal);
        Assert.Contains("'project-rename' { Invoke-ProjectRename }", main, StringComparison.Ordinal);
        Assert.Contains("'pipeline-rename' { Invoke-PipelineRename }", main, StringComparison.Ordinal);
        Assert.Contains("'library-rename' { Invoke-ResourceRename 'library' $Library }", main, StringComparison.Ordinal);
        Assert.Contains("'vault-rename' { Invoke-ResourceRename 'vault' $Vault }", main, StringComparison.Ordinal);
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
                     Path.Combine(root, "tests", "fixtures", "aetheus-prod-rename-harness.ps1"),
                     "-Scenario", scenario,
                     "-ScriptsDirectory", Path.Combine(root, "scripts")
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
