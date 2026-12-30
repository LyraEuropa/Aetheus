// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// The retry of a run whose Windows CI was skipped for lack of agent: every step that read what the skip published is
/// replayed, so nothing of it (a cap above all) stays on a candidate whose Windows CI runs after all, and the others keep
/// their result. The repository is the real one, over the EF in-memory provider; the same retry through the application and
/// PostgreSQL is <c>TriggerSkipWithoutAgentIntegrationTests</c>.
/// </summary>
public sealed class AgentSkipRetryReplayTests
{
    private const int RunId = 501;

    [Fact]
    public async Task TheCandidateV10_ReplaysTheVerdict_TheStepThatNamesTheCap_AndTheSecurity_NotTheOtherStages()
    {
        var (definition, yaml) = await ShippedTemplateResolution.ResolveWithSnapshotAsync(
            "application-candidate", "application-candidate-v10.yaml", """
                name: demo-candidate
                extends: application-candidate@1
                trigger: manual
                variables:
                  APPLICATION_CI_PIPELINE: "demo-ci"
                  APPLICATION_WINDOWS_CI_PIPELINE: "demo-ci-windows"
                stages: []
                """, []);

        // The skipped run went to its end: the Security told so, the capped verdict, the cap named; only the release failed.
        var replayed = await ReplayedAsync(yaml, definition, """
            {"APPLICATION_WINDOWS_CI_SKIPPED":"true","APPLICATION_WINDOWS_CI_PAYLOAD":"","CANDIDATE_GRADE_CAP":"B","CANDIDATE_GRADE_CAP_REASON":"windows-ci-skipped-without-agent"}
            """,
            new()
            {
                ["Produce security evidence and evaluate its gate"] = """{"ANALYSIS_SECURITY_GRADE":"B"}""",
                ["Grade the candidate without its Windows CI"] = """{"CANDIDATE_ASSURANCE_GRADE":"B","CANDIDATE_DEPLOYABLE":"true"}""",
                ["Name the grade cap for the release"] = """{"CANDIDATE_GRADE_CAP":"B","CANDIDATE_GRADE_CAP_REASON":"windows-ci-skipped-without-agent"}"""
            },
            "Restore factually deployed baseline contract", "Refuse unauthorized bootstrap before CI",
            "Build, test and package exact source", "Produce quality evidence and evaluate its gate",
            "Produce security evidence and evaluate its gate", "Validate V, rollback V-1 and teardown",
            "Grade the candidate without its Windows CI", "Name the grade cap for the release");

        Assert.Equal(
            ["Grade the candidate without its Windows CI", "Name the grade cap for the release", "Produce security evidence and evaluate its gate"],
            replayed);
    }

    /// <summary>Every way a step can have read what the skip published.</summary>
    [Theory]
    [InlineData("shell: echo $(WIN_SKIPPED)")]
    [InlineData("shell: echo $(WIN_SKIPPED:-false)")]
    [InlineData("shell: echo $(Windows.Build.WIN_SKIPPED)")]
    [InlineData("shell: test \"$WIN_SKIPPED\" = true")]
    [InlineData("shell: Write-Output $env:WIN_SKIPPED")]
    [InlineData("shell: echo $(ALIAS_OF_ALIAS)")]
    [InlineData("shell: echo $(STAGE_ALIAS)")]
    [InlineData("shell: echo done", "condition: \"eq(variables['WIN_SKIPPED'], 'true')\"")]
    [InlineData("shell: echo done", "working_directory: \"out/$(WIN_SKIPPED)\"")]
    [InlineData("type: tests", "publish_status_as: UNIT", "status_variables: [WIN_SKIPPED]")]
    [InlineData("type: release", "version: \"$(WIN_SKIPPED)\"")]
    [InlineData("type: aetheus", "function: cap-analysis-grade", "with: { variable: WIN_SKIPPED, cap: B, reason: demo }")]
    [InlineData("type: trigger", "pipeline: child", "variables: { SKIPPED: \"$(WIN_SKIPPED)\" }")]
    [InlineData("type: trigger", "pipeline: child", "parameters: { skipped: \"$(WIN_SKIPPED)\" }")]
    [InlineData("type: trigger", "pipeline: \"child-$(WIN_SKIPPED)\"")]
    public async Task AStepThatReadTheSkip_IsReplayed(params string[] lines) =>
        Assert.Equal(["Reader"], await ReplayedAsync(lines));

    [Theory]
    [InlineData("shell: echo unrelated")]
    [InlineData("shell: echo $(WIN_SKIPPED_BY_NOBODY) $NOT_WIN_SKIPPED")]
    [InlineData("shell: echo \"##aetheus[setvariable name=WIN_SKIPPED]false\"")]
    [InlineData("type: release", "version: \"1.0.0\"")]
    [InlineData("type: trigger", "pipeline: child", "variables: { SKIPPED: \"$(OTHER)\" }")]
    public async Task AStepThatDidNotReadIt_KeepsItsResult(params string[] lines) =>
        Assert.Empty(await ReplayedAsync(lines));

    [Fact]
    public async Task WhatReadAReplayedStep_IsReplayedToo_TheReleaseThatReadsTheVerdictIncluded_ButNotWhatRanBeforeTheSkip()
    {
        const string yaml = """
            name: demo
            trigger: manual
            variables:
              WIN_SKIPPED: "false"
            stages:
              - name: Before
                steps:
                  - name: Print the default
                    shell: echo $(WIN_SKIPPED)
              - name: Windows
                depends_on: [Before]
                steps:
                  - name: Build
                    type: trigger
                    pipeline: child
                    skip_without_agent: { os: windows, outputs: { WIN_SKIPPED: "true" } }
              - name: Security
                depends_on: [Windows]
                condition: "ne(variables['WIN_SKIPPED'], '')"
                steps:
                  - name: Gate
                    shell: echo gate
              - name: Verdict
                depends_on: [Security]
                steps:
                  - name: Grade
                    type: aetheus
                    function: grade-candidate-from-gates
                  - name: Read nothing
                    shell: echo nothing
              - name: Release
                depends_on: [Verdict]
                steps:
                  - name: Publish
                    type: release
                    version: "1.0.0"
            """;

        var replayed = await ReplayedAsync(yaml, YamlParsingHelper.ParseAndValidate(yaml)!, """{"WIN_SKIPPED":"true"}""",
            new() { ["Gate"] = """{"ANALYSIS_SECURITY_GRADE":"B"}""", ["Grade"] = """{"CANDIDATE_ASSURANCE_GRADE":"B"}""" },
            "Print the default", "Gate", "Grade", "Read nothing", "Publish");

        Assert.Equal(["Gate", "Grade", "Publish"], replayed);
    }

    [Fact]
    public async Task TheLegsOfAMatrixStageThatReadTheSkip_AreReplayed()
    {
        const string yaml = """
            name: demo
            trigger: manual
            stages:
              - name: Windows
                steps:
                  - name: Build
                    type: trigger
                    pipeline: child
                    skip_without_agent: { os: windows, outputs: { WIN_SKIPPED: "true" } }
              - name: Legs
                depends_on: [Windows]
                matrix: { flavor: [a, b] }
                steps:
                  - name: Reader
                    shell: echo $(WIN_SKIPPED)
                  - name: Other
                    shell: echo other
            """;
        var steps = new List<PipelineStepRun> { Skipped("Windows", "Build", """{"WIN_SKIPPED":"true"}""") };
        foreach (var leg in new[] { "a", "b" })
            foreach (var name in new[] { "Reader", "Other" })
                steps.Add(new PipelineStepRun
                {
                    StageName = "Legs",
                    StepName = $"{name} [{leg}]",
                    MatrixLeg = leg,
                    Status = TaskExecutionStatus.Success
                });

        Assert.Equal(["Reader [a]", "Reader [b]"], await RetryAsync(yaml, steps));
    }

    private static Task<List<string>> ReplayedAsync(string[] readerLines)
    {
        var yaml = $$"""
            name: demo
            trigger: manual
            variables:
              WIN_SKIPPED: "false"
              OTHER: "1"
              ALIAS: "win-$(WIN_SKIPPED)"
              ALIAS_OF_ALIAS: "$(ALIAS)"
            stages:
              - name: Windows
                steps:
                  - name: Build
                    type: trigger
                    pipeline: child
                    skip_without_agent: { os: windows, outputs: { WIN_SKIPPED: "true" } }
              - name: After
                depends_on: [Windows]
                variables:
                  STAGE_ALIAS: "$(ALIAS)"
                steps:
                  - name: Reader
                    {{string.Join("\n        ", readerLines)}}
            """;
        return ReplayedAsync(yaml, YamlParsingHelper.ParseAndValidate(yaml)!, """{"WIN_SKIPPED":"true"}""", [], "Reader");
    }

    /// <summary>The run whose trigger step skipped for lack of agent published <paramref name="skipOutputs"/>, whose steps
    /// <paramref name="succeeded"/> succeeded and whose others were never reached; the names a retry puts back to Pending
    /// among those that succeeded.</summary>
    private static Task<List<string>> ReplayedAsync(
        string yaml, PipelineYamlDefinition definition, string skipOutputs, Dictionary<string, string> outputs, params string[] succeeded)
    {
        var steps = YamlParsingHelper.FlattenJobs(definition)
            .SelectMany(stage => stage.Steps.Select(step => stage.Name.StartsWith("Windows", StringComparison.Ordinal)
                ? Skipped(stage.Name, step.Name, skipOutputs)
                : new PipelineStepRun
                {
                    StageName = stage.Name,
                    StepName = step.Name,
                    Status = succeeded.Contains(step.Name) ? TaskExecutionStatus.Success : TaskExecutionStatus.Cancelled,
                    OutputVariablesJson = outputs.GetValueOrDefault(step.Name)
                })).ToList();
        Assert.Equal(succeeded.Length, steps.Count(step => step.Status == TaskExecutionStatus.Success));
        return RetryAsync(yaml, steps);
    }

    private static async Task<List<string>> RetryAsync(string yaml, List<PipelineStepRun> steps)
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        await using var db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options, clock);
        db.PipelineRuns.Add(new PipelineRun { Id = RunId, Status = PipelineStatus.Failed, YamlSnapshot = yaml });
        steps.Add(new PipelineStepRun { StageName = "Last", StepName = "Failed", Status = TaskExecutionStatus.Failed });
        for (var index = 0; index < steps.Count; index++)
            (steps[index].Id, steps[index].Order, steps[index].PipelineRunId) = (index + 1, index + 1, RunId);
        db.PipelineStepRuns.AddRange(steps);
        await db.SaveChangesAsync(token);
        var succeeded = steps.Where(step => step.Status == TaskExecutionStatus.Success).ToList();

        await new PipelineLifecycleRepository(db, clock).ResetFailedStepRunsAsync(RunId, token);

        var replayed = succeeded.Where(step => step.Status == TaskExecutionStatus.Pending).ToList();
        Assert.All(replayed, step => Assert.Null(step.OutputVariablesJson));
        Assert.All(succeeded.Except(replayed), step => Assert.Equal(TaskExecutionStatus.Success, step.Status));
        return [.. replayed.Select(step => step.StepName).Order(StringComparer.Ordinal)];
    }

    private static PipelineStepRun Skipped(string stage, string step, string outputs) => new()
    {
        StageName = stage,
        StepName = step,
        Status = TaskExecutionStatus.Skipped,
        SkippedReason = PipelineProblem.Of(
            PipelineProblemCodes.TriggerSkippedWithoutAgent, "skipped for lack of agent", ("step", step)).ToStored(),
        OutputVariablesJson = outputs
    };
}
