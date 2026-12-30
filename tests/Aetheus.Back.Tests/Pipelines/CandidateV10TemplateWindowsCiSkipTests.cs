// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// User decision 2026-12-21: application-candidate v10 makes the Windows CI of a desktop application optional at run time.
/// Its trigger step declares <c>skip_without_agent</c> (the engine's side is TriggerSkipWithoutAgentTests); here the
/// template is resolved by the real <see cref="PipelineTemplateResolver"/>, its variables expanded by the engine's own
/// <see cref="PipelineVariableExpansion"/> and, for a skipped Windows CI, the outputs the skipped step declares applied as
/// the dispatcher applies step outputs before it evaluates a condition. What is proved is what each later stage reads in
/// the two cases, not a run on two agents (that one is named in docs/runbooks/application-de-bureau-maui-sur-agent-windows.md).
/// </summary>
public sealed class CandidateV10TemplateWindowsCiSkipTests
{
    [Fact]
    public async Task TheWindowsCiStep_IsSkippedWithoutAWindowsAgent_After120sWithoutOneByDefault()
    {
        var (stages, variables) = await ResolveAsync(windows: true, skipped: false);

        var trigger = Assert.Single(Assert.Single(stages, stage => stage.Name == "Windows CI").Steps);
        var wait = Assert.IsType<PipelineTriggerAgentWaitDefinition>(trigger.SkipWithoutAgent);
        Assert.Equal("windows", wait.Os);
        Assert.Equal(120, PipelineTriggerAgentWait.ResolveWaitSeconds(wait, variables));
        Assert.Equal(7200, trigger.TimeoutSeconds);
        var errors = new List<string>();
        PipelineTriggerAgentWait.Validate(errors, trigger, "stage 'Windows CI'");
        Assert.Empty(errors);
    }

    [Fact]
    public async Task WithAWindowsAgent_TheCandidateIsV9_TheReleaseCarriesTheWindowsPayload_AndNothingIsCapped()
    {
        var (stages, variables) = await ResolveAsync(windows: true, skipped: false);

        Assert.True(ShippedTemplateResolution.Met(Assert.Single(stages, stage => stage.Name == "Windows CI").Condition, variables));
        var release = Assert.Single(Release(stages), step => ShippedTemplateResolution.Met(step.Condition, variables));
        Assert.Equal("demo-ci-windows", PipelineRunHelpers.SubstituteVariables(release.ArtifactSourcePipeline!, variables));
        Assert.All(SecurityTriggers(stages), step =>
            Assert.Equal("false", PipelineRunHelpers.SubstituteVariables(step.Variables["APPLICATION_WINDOWS_CI_SKIPPED"], variables)));
        Assert.Equal(string.Empty, variables["CANDIDATE_GRADE_CAP"]);
        // The normal case asks nothing new of the agent.
        Assert.Empty(Assert.Single(Verdict(stages), step => ShippedTemplateResolution.Met(step.Condition, variables)).With);
        Assert.Equal(["Quality", "Windows CI"], Assert.Single(stages, stage => stage.Name == "Security").DependsOn);
    }

    [Fact]
    public async Task WindowsCiSkipped_TheReleaseCarriesTheLinuxPayload_TheSecurityIsTold_AndTheGradeIsCappedAtB()
    {
        var (stages, variables) = await ResolveAsync(windows: true, skipped: true);

        var release = Assert.Single(Release(stages), step => ShippedTemplateResolution.Met(step.Condition, variables));
        Assert.Equal("demo-ci", PipelineRunHelpers.SubstituteVariables(release.ArtifactSourcePipeline!, variables));
        Assert.All(SecurityTriggers(stages), step =>
            Assert.Equal("true", PipelineRunHelpers.SubstituteVariables(step.Variables["APPLICATION_WINDOWS_CI_SKIPPED"], variables)));
        Assert.Equal("B", variables["CANDIDATE_GRADE_CAP"]);
        Assert.Equal("windows-ci-skipped-without-agent", variables["CANDIDATE_GRADE_CAP_REASON"]);
        // The cap is handed to the verdict as parameters: an agent that does not know them refuses the step (and the
        // candidate fails), it never publishes an A by ignoring a variable.
        var verdict = Assert.Single(Verdict(stages), step => ShippedTemplateResolution.Met(step.Condition, variables));
        Assert.Equal("grade-candidate-from-gates", verdict.Function);
        Assert.Equal("B", PipelineRunHelpers.SubstituteVariables(verdict.With["grade_cap"], variables));
        Assert.Equal("windows-ci-skipped-without-agent", PipelineRunHelpers.SubstituteVariables(verdict.With["grade_cap_reason"], variables));
    }

    /// <summary>W6: APPLICATION_WINDOWS_CI_SKIPPED is a run variable, so a launch can set it by hand. Whatever the value, the
    /// candidate that does not read "false" is capped at B, and the reason says that the run was told so; it names no missing
    /// agent, which nobody looked for. A cap or a reason emptied by hand does not lift it.</summary>
    [Theory]
    [InlineData("true", null)]
    [InlineData("TRUE", null)]
    [InlineData(" true ", null)]
    [InlineData("yes", null)]
    [InlineData("", null)]
    [InlineData("true", "A")]
    public async Task WindowsCiSkippedForcedByHand_IsCappedAtB_AndTheReleaseSaysWhy(string forced, string? cap)
    {
        var (stages, variables) = await ResolveAsync(windows: true, skipped: false);
        variables["APPLICATION_WINDOWS_CI_SKIPPED"] = forced;
        if (cap is not null) variables["CANDIDATE_GRADE_CAP"] = cap;

        var verdict = Assert.Single(Verdict(stages), step => ShippedTemplateResolution.Met(step.Condition, variables));

        Assert.Equal("B", PipelineRunHelpers.SubstituteVariables(verdict.With["grade_cap"], variables));
        Assert.Equal("windows-ci-declared-skipped", PipelineRunHelpers.SubstituteVariables(verdict.With["grade_cap_reason"], variables));
        Assert.Equal(
            "echo \"##aetheus[setvariable name=CANDIDATE_GRADE_CAP]B\"\necho \"##aetheus[setvariable name=CANDIDATE_GRADE_CAP_REASON]windows-ci-declared-skipped\"",
            CapNaming(stages, variables));
    }

    /// <summary>The Windows CI the project declares, emptied at the launch: with what the launch writes then
    /// (<c>PipelineWindowsCiDeclaration</c>), no Windows CI runs, the release carries the Linux payload and the verdict is
    /// capped, the reason saying so.</summary>
    [Fact]
    public async Task WindowsCiEmptiedAtLaunch_IsCappedAtB_LikeASkippedOne_UnderItsOwnReason()
    {
        var (stages, variables) = await ResolveAsync(windows: false, skipped: false);
        variables["APPLICATION_WINDOWS_CI_SKIPPED"] = "true";
        variables["CANDIDATE_GRADE_CAP_REASON"] = GradeCapReasons.WindowsCiEmptiedAtLaunch;

        Assert.False(ShippedTemplateResolution.Met(Assert.Single(stages, stage => stage.Name == "Windows CI").Condition, variables));
        var release = Assert.Single(Release(stages), step => ShippedTemplateResolution.Met(step.Condition, variables));
        Assert.Equal("$(APPLICATION_CI_PIPELINE)", release.ArtifactSourcePipeline);
        Assert.All(SecurityTriggers(stages), step =>
            Assert.Equal("true", PipelineRunHelpers.SubstituteVariables(step.Variables["APPLICATION_WINDOWS_CI_SKIPPED"], variables)));
        var verdict = Assert.Single(Verdict(stages), step => ShippedTemplateResolution.Met(step.Condition, variables));
        Assert.Equal("B", PipelineRunHelpers.SubstituteVariables(verdict.With["grade_cap"], variables));
        Assert.Equal("windows-ci-emptied-at-launch", PipelineRunHelpers.SubstituteVariables(verdict.With["grade_cap_reason"], variables));
        Assert.Contains("CANDIDATE_GRADE_CAP_REASON]windows-ci-emptied-at-launch", CapNaming(stages, variables), StringComparison.Ordinal);
    }

    /// <summary>The release reads the cap from the outputs of the steps: the step that names it runs with the capped verdict
    /// only.</summary>
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "windows-ci-skipped-without-agent")]
    public async Task TheCapIsNamedForTheRelease_OnlyWhenThereIsOne(bool skipped, string? reason)
    {
        var (stages, variables) = await ResolveAsync(windows: true, skipped);

        var naming = CapNaming(stages, variables);

        Assert.Equal(reason is not null, naming is not null);
        if (reason is not null) Assert.Contains($"CANDIDATE_GRADE_CAP_REASON]{reason}", naming, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WindowsCiSkipped_EveryStageOfTheCandidateCompletes_AndTheRunEndsSuccess()
    {
        // The Windows CI step is skipped by the engine's real transition; every other step of the template ends Success.
        // The engine's own readings then follow: stage progress, failed steps and the final status they decide.
        var (stages, variables) = await ResolveAsync(windows: true, skipped: true);
        var token = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
        await using var db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options, clock);
        var steps = stages.SelectMany(stage => stage.Steps.Select(step => (Stage: stage.Name, step.Name))).ToList();
        db.PipelineStepRuns.AddRange(steps.Select((step, index) => new PipelineStepRun
        {
            Id = index + 1,
            PipelineRunId = 7,
            StageName = step.Stage,
            StepName = step.Name,
            Status = step.Stage == "Windows CI" ? TaskExecutionStatus.Running : TaskExecutionStatus.Success
        }));
        await db.SaveChangesAsync(token);
        var repository = new PipelineCoreRepository(db, clock, NullLogger.Instance, Substitute.For<IPipelineTaskLifecycle>());
        Assert.DoesNotContain("Windows CI", (await repository.GetStageProgressAsync(7, token)).Completed);

        var wait = Assert.Single(Assert.Single(stages, stage => stage.Name == "Windows CI").Steps).SkipWithoutAgent!;
        Assert.True(await repository.TrySkipTriggerStepAsync(
            steps.FindIndex(step => step.Stage == "Windows CI") + 1, null, PipelineTriggerAgentWait.OutputsJson(wait, variables),
            "skipped for lack of agent", clock.GetUtcNow().UtcDateTime, token));

        var progress = await repository.GetStageProgressAsync(7, token);
        Assert.All(stages, stage => Assert.Contains(stage.Name, progress.Completed));
        var failed = await repository.HasAnyFailedStepInRunAsync(7, token);
        Assert.Equal(PipelineStatus.Success, PipelineRunScheduler.DecideFinalStatus(cancelled: false, failed, swallowedFailure: false));
    }

    [Fact]
    public async Task WithoutAWindowsCi_NothingChangesFromV9()
    {
        var (stages, variables) = await ResolveAsync(windows: false, skipped: false);

        Assert.False(ShippedTemplateResolution.Met(Assert.Single(stages, stage => stage.Name == "Windows CI").Condition, variables));
        var release = Assert.Single(Release(stages), step => ShippedTemplateResolution.Met(step.Condition, variables));
        Assert.Equal("$(APPLICATION_CI_PIPELINE)", release.ArtifactSourcePipeline);
        Assert.Equal(string.Empty, variables["CANDIDATE_GRADE_CAP"]);
        Assert.Empty(Assert.Single(Verdict(stages), step => ShippedTemplateResolution.Met(step.Condition, variables)).With);
    }

    private static IEnumerable<PipelineStepDefinition> Verdict(List<PipelineStageDefinition> stages) =>
        Assert.Single(stages, stage => stage.Name == "Candidate verdict").Steps.Where(step => !string.IsNullOrWhiteSpace(step.Function));

    /// <summary>What the step that names the cap runs, null when its condition skips it.</summary>
    private static string? CapNaming(List<PipelineStageDefinition> stages, Dictionary<string, string> variables) =>
        Assert.Single(stages, stage => stage.Name == "Candidate verdict").Steps
            .Where(step => !string.IsNullOrWhiteSpace(step.Shell) && ShippedTemplateResolution.Met(step.Condition, variables))
            .Select(step => PipelineRunHelpers.SubstituteVariables(step.Shell!, variables).Trim().ReplaceLineEndings("\n"))
            .SingleOrDefault();

    private static IEnumerable<PipelineStepDefinition> Release(List<PipelineStageDefinition> stages) =>
        Assert.Single(stages, stage => stage.Name == "Candidate").Steps;

    private static IEnumerable<PipelineStepDefinition> SecurityTriggers(List<PipelineStageDefinition> stages) =>
        Assert.Single(stages, stage => stage.Name == "Security").Steps;

    private static async Task<(List<PipelineStageDefinition> Stages, Dictionary<string, string> Variables)> ResolveAsync(
        bool windows, bool skipped)
    {
        var pipeline = $"""
            name: demo-candidate
            extends: application-candidate@1
            trigger: manual
            variables:
              APPLICATION_CI_PIPELINE: "demo-ci"
              APPLICATION_QUALITY_PIPELINE: "demo-quality"
              APPLICATION_SECURITY_PIPELINE: "demo-security"
              APPLICATION_QA_PIPELINE: "demo-qa"
            {(windows ? "  APPLICATION_WINDOWS_CI_PIPELINE: \"demo-ci-windows\"" : string.Empty)}
            stages: []
            """;
        var definition = await ShippedTemplateResolution.ResolveAsync(
            "application-candidate", "application-candidate-v10.yaml", pipeline, []);
        var stages = YamlParsingHelper.FlattenJobs(definition);
        var variables = new Dictionary<string, string>(definition.Variables, StringComparer.OrdinalIgnoreCase);
        PipelineVariableExpansion.ExpandResolved(variables, new HashSet<string>(), new HashSet<string>());
        if (skipped)
        {
            var wait = Assert.Single(Assert.Single(stages, stage => stage.Name == "Windows CI").Steps).SkipWithoutAgent!;
            PipelineVariableExpansion.ApplyStepOutputs(
                variables, new HashSet<string>(),
                [new StepOutputProjection("Windows CI", "Build, test and package the Windows head on a Windows agent",
                    PipelineTriggerAgentWait.OutputsJson(wait, variables))]);
        }
        return (stages, variables);
    }
}
