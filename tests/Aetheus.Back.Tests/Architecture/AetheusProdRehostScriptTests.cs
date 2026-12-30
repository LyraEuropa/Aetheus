// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using Aetheus.Shared.Components.Pipelines;
using Aetheus.Tests.Shared;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// Runs <c>pipeline-source</c> and <c>repo-detach</c> of <c>scripts/aetheus-prod.ps1</c> (<c>scripts/aetheus-prod-repoint.ps1</c>)
/// in PowerShell through <c>tests/fixtures/aetheus-prod-rehost-harness.ps1</c>: the API is a double, so this covers the plan, every
/// refusal and what is sent. The same commands against the real server: <c>AetheusProdRehostScriptHttpIntegrationTests</c>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AetheusProdRehostScriptTests
{
    private const string Sync = "POST /api/external-repos/project/50/sync";
    private const string Detach = $"WRITES: 2 {Sync}, DELETE /api/external-repos/project/50?sourceRepositoryId=63\n";

    [PlatformFact("windows")]
    public async Task Source_WhatIf_ShowsTheChangeAndSendsNothing()
    {
        var output = await RunAsync("source", "whatif");

        Assert.Contains("OUT:   sourceRepositoryId: null, the project's default: 59 'omnieurope-widget' (mirror) -> 63 'lyraeuropa-widget' (source)", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   definition: Aetheus commits .pipeline/ci.yaml on develop of repository 63", output, StringComparison.Ordinal);
        Assert.Contains("OUT:   no run in progress or waiting", output, StringComparison.Ordinal);
        Assert.Contains("OUT: WhatIf: PUT /api/Pipelines/1 not sent; fields it would change: sourceRepositoryId;", output, StringComparison.Ordinal);
        AssertNothingSent(output, "OUTCOME: completed");
    }

    [PlatformTheory("windows")]
    [InlineData("apply")]
    [InlineData("run-elsewhere")]
    [InlineData("file-same")]
    [InlineData("file-unrelated")]
    public async Task Source_SendsEveryFieldAsReadWithTheNewRepository_ThenReadsBack(string scenario)
    {
        // An unrelated definition stands at the pipeline's own path in one of them: the save would overwrite it.
        var output = await RunAsync("source", scenario);
        if (scenario == "file-unrelated")
        {
            AssertNothingSent(output, "already holds another definition for this pipeline");
            return;
        }

        Assert.Contains("WRITES: 1 PUT /api/Pipelines/1\n", output, StringComparison.Ordinal);
        var body = output.Split('\n').Single(line => line.StartsWith("BODY: ", StringComparison.Ordinal))["BODY: ".Length..];
        // The names and types of the server's own request: an unknown or missing field fails here.
        var request = JsonSerializer.Deserialize<UpdatePipelineRequest>(body,
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow })!;
        Assert.Equal(new UpdatePipelineRequest
        {
            Name = "ci",
            Description = "d",
            YamlDefinition = "name: ci\nsource_branch: \"develop\"\nstages: []\n",
            ProjectId = 50,
            SourceRepositoryId = 63,
            SourceBranch = "develop",
            EnvironmentId = 7,
            ProjectServerId = 8,
            AiRunnerProfileId = 9
        }, request);
        Assert.Contains("OUT:   no other field differs.", output, StringComparison.Ordinal);
        Assert.Contains("OUT: Reads now: repository 63, .pipeline/ci.yaml on develop", output, StringComparison.Ordinal);
        Assert.Contains("OUT: Way back: pipeline-source -Pipeline 1 -Repo 59 (the repository it reads today", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    public async Task Source_BackToTheMirror_SaysTheFileIsRemoved()
    {
        var output = await RunAsync("source", "to-mirror");

        Assert.Contains("OUT:   definition: Aetheus removes .pipeline/ci.yaml from develop of repository 63", output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 1 PUT /api/Pipelines/1\n", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    public async Task Source_AlreadyBound_SendsNothing() =>
        AssertNothingSent(await RunAsync("source", "already"), "already bound to repository 63");

    [PlatformTheory("windows")]
    [InlineData("branch-main", "  sourceBranch: main -> develop", "Aetheus commits .pipeline/ci.yaml on develop", "Way back: pipeline-source -Pipeline 1 -Repo 59 -Branch main")]
    [InlineData("branch-unset", "  sourceBranch: none, the default branch 'develop' -> develop", "Aetheus commits .pipeline/ci.yaml on develop", "-Repo 59 -Branch main")]
    [InlineData("branch-file-stored", "  sourceBranch: main -> develop", "Aetheus commits .pipeline/ci.yaml on develop", "-Repo 59 -Branch main")]
    [InlineData("branch-bound", "  sourceRepositoryId: 63 'lyraeuropa-widget' (source), unchanged", "Aetheus removes .pipeline/ci.yaml from main of repository 63", "-Repo 63 -Branch main")]
    public async Task Source_WithABranch_MovesItInBothPlaces_AndNamesTheLinesItLeaves(string scenario, string move, string file, string back)
    {
        var output = await RunAsync("source", scenario);

        foreach (var shown in new[] { move, file, back, "not changed by -Branch, line 3: branches: - main", "not changed by -Branch, line 7: source_branch: main", "no other field differs.", "Reads now: repository 63, .pipeline/ci.yaml on develop" })
            Assert.Contains(shown, output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 1 PUT /api/Pipelines/1\n", output, StringComparison.Ordinal);
        var body = JsonDocument.Parse(output.Split('\n').Single(line => line.StartsWith("BODY: ", StringComparison.Ordinal))["BODY: ".Length..]).RootElement;
        Assert.Equal(("develop", 63, 7), (body.GetProperty("sourceBranch").GetString(), body.GetProperty("sourceRepositoryId").GetInt32(), body.GetProperty("environmentId").GetInt32()));
        Assert.Equal("name: ci\nsource_branch: \"develop\"\nbranches:\n  - main\nstages:\n  - pipeline: other\n    source_branch: main\n", body.GetProperty("yamlDefinition").GetString());
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    public async Task Source_AlreadyBoundOnTheBranch_SendsNothing() =>
        AssertNothingSent(await RunAsync("source", "branch-done"), "already bound to repository 63 'lyraeuropa-widget' (source) on develop");

    [PlatformTheory("windows")]
    [InlineData("branch-missing", "has no branch 'release', which pipeline 1 would read")]
    [InlineData("branch-file-differs", ".pipeline/ci.yaml on develop of repository 63 already holds another definition")]
    [InlineData("other-project", "repository 70 'elsewhere' belongs to project 51, not to project 50")]
    [InlineData("unknown", "no readable repository has the id 99")]
    [InlineData("configuration", "holds the configuration files of project 50")]
    [InlineData("imported", "is imported read-only from .pipeline/ci.yaml")]
    [InlineData("no-project", "belongs to no project")]
    [InlineData("empty", "is empty: push its branches first")]
    [InlineData("other-default", "'develop' today, 'main' in repository 63")]
    [InlineData("no-branch", "has no branch 'release'")]
    [InlineData("file-differs", ".pipeline/ci.yaml on develop of repository 63 already holds another definition")]
    [InlineData("file-elsewhere", ".pipeline/build.yml on develop of repository 63 already holds another definition")]
    [InlineData("run-active", "unfinished run(s): 900 of 'ci' (WaitingForApproval)")]
    public async Task Source_Refused_SendsNothing(string scenario, string reason)
    {
        var output = await RunAsync("source", scenario);

        Assert.Contains("OUTCOME: ArgumentException", output, StringComparison.Ordinal);
        AssertNothingSent(output, reason);
    }

    [PlatformTheory("windows")]
    [InlineData("runs-unknown", "HTTP 403")]
    [InlineData("runs-full", "100 unfinished runs at most")]
    public async Task Source_WhenTheApiDoesNotTellTheRuns_SaysItWasNotChecked(string scenario, string why)
    {
        var output = await RunAsync("source", scenario);

        Assert.Contains("OUT: NOT CHECKED: whether a run of this pipeline is in progress", output, StringComparison.Ordinal);
        Assert.Contains(why, output, StringComparison.Ordinal);
        Assert.DoesNotContain("no run in progress", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    public async Task Source_AnotherFieldLostWithTheSave_IsAFailure()
    {
        var output = await RunAsync("source", "loses-field");

        Assert.Contains("OUT:   differs: environmentId: 7 -> null", output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: AetheusApiException", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData("whatif", "OUT: WhatIf: DELETE /api/external-repos/project/50?sourceRepositoryId=63 not sent.", "OUTCOME: completed")]
    [InlineData("whatif", "OUT:   the mirror was NOT synchronized", "OUTCOME: completed")]
    [InlineData("whatif-stale", "REFUSED: the mirror is not up to date (status Error, last error: repository not found)", "OUTCOME: ArgumentException")]
    [InlineData("no-confirm", "0 inventory(ies), 0 package(s)", "run it again with -ConfirmName 'LE-Widget'")]
    [InlineData("wrong-confirm", "'le-widget' is not the name of project 50", "OUTCOME: ArgumentException")]
    public async Task Detach_WithoutTheConfirmation_SendsNothing(string scenario, string shown, string outcome)
    {
        var output = await RunAsync("detach", scenario);

        Assert.Contains(shown, output, StringComparison.Ordinal);
        AssertNothingSent(output, outcome);
    }

    [PlatformFact("windows")]
    public async Task Detach_ShowsWhatIsLost_ThenDeletesAndReadsBack()
    {
        var output = await RunAsync("detach", "apply");

        foreach (var line in new[]
                 {
                     "  mirror synchronized: Ready, fetched 2026-12-28 20:00:00 UTC",
                     $"  branch develop {new string('1', 40)}: contained, repository 63 is ahead at {new string('2', 40)}",
                     $"  branch main {new string('1', 40)}: same commit",
                     "  the project's source becomes 63 'lyraeuropa-widget' (source), before any older repository of the project",
                     "LOST FOR GOOD with the mirror:",
                     "  pull requests: 3",
                     "  branch policies: 1",
                     "  branch protection rules: 2",
                     "  automatic dependency updates: 2 listed for the project (50 at most)",
                     "  package inventory: 1 inventory(ies), 41 package(s)",
                     "  tags that repository 63 lacks or has elsewhere: none",
                     "  NOT COMPARED: the references of the mirror that are neither a branch nor a tag",
                     "Read back: project 50 has 2 repository(ies): 63 'lyraeuropa-widget' (source), 65 'le-config' (configuration)",
                     "Detached: the 2 pipeline(s) and the project's other fields are unchanged"
                 })
            Assert.Contains($"OUT: {line}", output, StringComparison.Ordinal);
        Assert.Contains(Detach, output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData("none", "has no external repository to detach")]
    [InlineData("old-server", "this server is too old to keep a chosen repository as the project's source")]
    [InlineData("keep-mirror", "is the mirror of an external repository, not a hosted one")]
    [InlineData("other-project", "belongs to project 51, not to project 50")]
    [InlineData("unknown", "no readable repository has the id 99")]
    [InlineData("configuration", "holds the configuration files of project 50")]
    public async Task Detach_OfWhatIsNotTheMirrorAndItsReplacement_SendsNothing_EvenConfirmed(string scenario, string reason)
    {
        var output = await RunAsync("detach", scenario);

        Assert.Contains("OUTCOME: ArgumentException", output, StringComparison.Ordinal);
        AssertNothingSent(output, reason);
    }

    /// <summary>The mirror is synchronized, then judged: nothing else is sent.</summary>
    [PlatformTheory("windows")]
    [InlineData("sync-failed", "the mirror is not up to date (status Error, last error: repository not found)")]
    [InlineData("sync-error", "the mirror is not up to date (status Ready, last error: repository not found)")]
    [InlineData("sync-moves", "branch 'main': repository 63 is at 1111111111111111111111111111111111111111, whose history does not contain 2222222222222222222222222222222222222222")]
    [InlineData("tags-lost", "2 tag(s) of the mirror would be lost: v-moved (1111111, repository 63 has it at 2222222), v-old (4444444, not in repository 63)", "-AcceptMissingTags")]
    [InlineData("unbound", "pipeline 1 'ci' names no repository", "pipeline 2 'candidate' is bound to the mirror")]
    [InlineData("workspace", "pipeline 2 'candidate' takes its workspace from the mirror by name")]
    [InlineData("missing-branch", "branch 'main' (1111111111111111111111111111111111111111) is not in repository 63")]
    [InlineData("diverged", "repository 63 is at 3333333333333333333333333333333333333333, whose history does not contain 1111111111111111111111111111111111111111")]
    [InlineData("no-mirror-branch", "the API lists no branch of the mirror")]
    [InlineData("run-active", "unfinished run(s): 900 of 'ci' (WaitingForApproval)")]
    [InlineData("runs-unknown", "whether a run of the project is in progress is unknown")]
    public async Task Detach_Refused_DeletesNothing_EvenConfirmed(string scenario, params string[] reasons)
    {
        var output = await RunAsync("detach", scenario);

        Assert.Contains("OUTCOME: ArgumentException", output, StringComparison.Ordinal);
        Assert.Contains("Nothing deleted.", output, StringComparison.Ordinal);
        Assert.Contains($"WRITES: 1 {Sync}\n", output, StringComparison.Ordinal);
        foreach (var reason in reasons) Assert.Contains(output.Split('\n'), line => line.StartsWith("OUT: REFUSED: ", StringComparison.Ordinal) && line.Contains(reason, StringComparison.Ordinal));
    }

    [PlatformTheory("windows")]
    [InlineData("far-behind", ": contained, repository 63 is ahead at")]
    [InlineData("no-inventory", "package inventory: count not given by the API (HTTP 404)")]
    [InlineData("older-hosted", "the project's source becomes 63 'lyraeuropa-widget' (source), before any older repository")]
    [InlineData("tags-accepted", "  tags that repository 63 lacks or has elsewhere: v-moved (1111111, repository 63 has it at 2222222), v-old (4444444, not in repository 63)")]
    [InlineData("folder-left", "OUT: WARNING: The folder 50/omnieurope-widget.git could not be deleted")]
    [InlineData("delete-silent", "Read again: project 50 has no external repository any more.")]
    public async Task Detach_Allowed_SaysWhatIsParticular(string scenario, string shown)
    {
        var output = await RunAsync("detach", scenario);

        Assert.Contains(shown, output, StringComparison.Ordinal);
        Assert.Contains(Detach, output, StringComparison.Ordinal);
        Assert.Contains("OUTCOME: completed", output, StringComparison.Ordinal);
    }

    [PlatformTheory("windows")]
    [InlineData("delete-refused", "HTTP 403")]
    [InlineData("delete-half", "still has the external repository 'omnieurope-widget'")]
    [InlineData("older-ignored", "the project's source is repository 45, not 63")]
    [InlineData("pipeline-lost", "pipeline 2 field sourceRepositoryId: 63 -> null")]
    public async Task Detach_ThatDoesNotEndAsAnnounced_IsAFailure(string scenario, string reason)
    {
        var output = await RunAsync("detach", scenario);

        Assert.Contains("OUTCOME: AetheusApiException", output, StringComparison.Ordinal);
        Assert.Contains(reason, output, StringComparison.Ordinal);
        Assert.DoesNotContain("OUT: Detached", output, StringComparison.Ordinal);
    }

    [Fact]
    public void MainScript_DocumentsAndDispatchesTheTwoCommands()
    {
        var main = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "scripts", "aetheus-prod.ps1"));

        Assert.Contains("pipeline-source -Pipeline <id> -Repo <id> [-Branch develop] [-WhatIf]", main, StringComparison.Ordinal);
        Assert.Contains("repo-detach -Project <id> -Repo <id> [-WhatIf] [-AcceptMissingTags] [-ConfirmName <project name>]", main, StringComparison.Ordinal);
        Assert.Contains("'pipeline-source' { Invoke-PipelineSource }", main, StringComparison.Ordinal);
        Assert.Contains("'repo-detach' { Invoke-RepositoryDetach }", main, StringComparison.Ordinal);
    }

    private static void AssertNothingSent(string output, string reason)
    {
        Assert.Contains(reason, output, StringComparison.Ordinal);
        Assert.Contains("WRITES: 0 \n", output, StringComparison.Ordinal);
    }

    private static async Task<string> RunAsync(string action, string scenario)
    {
        var root = FindRepositoryRoot();
        var startInfo = new ProcessStartInfo("pwsh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        string[] arguments =
        [
            "-NoLogo", "-NoProfile", "-NonInteractive", "-File",
            Path.Combine(root, "tests", "fixtures", "aetheus-prod-rehost-harness.ps1"),
            "-Action", action, "-Scenario", scenario, "-ScriptsDirectory", Path.Combine(root, "scripts")
        ];
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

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
