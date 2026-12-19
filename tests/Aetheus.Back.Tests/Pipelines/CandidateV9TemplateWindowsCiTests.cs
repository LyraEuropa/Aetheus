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
/// D18-24f: a desktop application has two CI pipelines (<c>&lt;app&gt;-ci</c> on a Linux agent, <c>&lt;app&gt;-ci-windows</c>
/// on the Windows agent), because one <c>os: linux</c> step places a whole run on one agent. application-candidate v9 triggers
/// the second one through the optional APPLICATION_WINDOWS_CI_PIPELINE, waits for it in the Security and the verdict and releases its payload
/// (the one that holds the setup). Left empty, v9 triggers and releases exactly as v8.
/// The template is resolved by the real <see cref="PipelineTemplateResolver"/>; the trigger and the release are read, not run
/// (a run needs two agents: that is the run named in docs/runbooks/application-de-bureau-maui-sur-agent-windows.md).
/// </summary>
public sealed class CandidateV9TemplateWindowsCiTests
{
    [Fact]
    public async Task WithoutAWindowsCi_TheStageIsSkipped_AndTheReleaseCarriesTheCiPayloadAsInV8()
    {
        var (stages, variables) = await ResolveAsync(windows: false);

        var windowsCi = Assert.Single(stages, stage => stage.Name == "Windows CI");
        Assert.False(ShippedTemplateResolution.Met(windowsCi.Condition, variables));
        var release = Assert.Single(Assert.Single(stages, stage => stage.Name == "Candidate").Steps, step => ShippedTemplateResolution.Met(step.Condition, variables));
        Assert.Equal("$(APPLICATION_CI_PIPELINE)", release.ArtifactSourcePipeline);
    }

    [Fact]
    public async Task WithAWindowsCi_ItIsTriggeredOnAWindowsAgentBesideTheCi_AndTheVerdictWaitsForIt()
    {
        var (stages, variables) = await ResolveAsync(windows: true);

        var windowsCi = Assert.Single(stages, stage => stage.Name == "Windows CI");
        Assert.True(ShippedTemplateResolution.Met(windowsCi.Condition, variables));
        Assert.Equal(Assert.Single(stages, stage => stage.Name == "CI").DependsOn, windowsCi.DependsOn);
        var trigger = Assert.Single(windowsCi.Steps);
        Assert.Equal("trigger", trigger.Type);
        Assert.Equal("$(APPLICATION_WINDOWS_CI_PIPELINE)", trigger.Pipeline);
        Assert.Equal("windows", trigger.Parameters["agentOs"]);
        Assert.Equal("$(APPLICATION_VERSION)", trigger.Variables["APP_VERSION"]);
        Assert.Contains("Windows CI", Assert.Single(stages, stage => stage.Name == "Candidate verdict").DependsOn);
    }

    [Fact]
    public async Task WithAWindowsCi_TheReleaseCarriesTheWindowsPayload_NotTheLinuxOne()
    {
        var (stages, variables) = await ResolveAsync(windows: true);

        var release = Assert.Single(Assert.Single(stages, stage => stage.Name == "Candidate").Steps, step => ShippedTemplateResolution.Met(step.Condition, variables));
        Assert.Equal("$(APPLICATION_WINDOWS_CI_PIPELINE)", release.ArtifactSourcePipeline);
        Assert.Equal("release", release.Type);
    }

    [Fact]
    public async Task TheLinuxCiStillRunsFirst_SoTheQualityAndQaReadItsEvidence()
    {
        var (stages, _) = await ResolveAsync(windows: true);

        Assert.Equal(["CI"], Assert.Single(stages, stage => stage.Name == "Quality").DependsOn);
        Assert.Equal(["CI"], Assert.Single(stages, stage => stage.Name == "QA").DependsOn);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheSecurityWaitsForTheWindowsCi_WhoseSucceededRunItsPayloadRestoreRequires(bool windows)
    {
        // The wizard points a desktop application's security at the Windows CI (APPLICATION_WINDOWS_CI_PIPELINE), and its
        // "Restore exact CI desktop payload" step refuses a source run that has not succeeded: Security must start after it.
        var (stages, _) = await ResolveAsync(windows);

        Assert.Equal(["Quality", "Windows CI"], Assert.Single(stages, stage => stage.Name == "Security").DependsOn);
    }

    [Fact]
    public async Task WithoutAWindowsCi_ItsSkippedStageCountsAsDone_SoTheSecurityStartsAfterTheQualityAsInV8()
    {
        // The engine's own reading of a run: the scheduler marks the steps of a stage whose condition is false Skipped
        // (PipelineRunFinalizer.MarkStepsConditionNotMet), and a stage counts as completed for its dependents when every step
        // passed, was cancelled or was skipped (PipelineCoreRepository.GetStageProgressAsync, read here on a real DbContext).
        var (stages, variables) = await ResolveAsync(windows: false);
        Assert.False(ShippedTemplateResolution.Met(Assert.Single(stages, stage => stage.Name == "Windows CI").Condition, variables));
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
        await using var db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options, clock);
        db.PipelineStepRuns.AddRange(
            Step(1, "Check bootstrap allowed", "Refuse unauthorized bootstrap before CI", TaskExecutionStatus.Success),
            Step(2, "CI", "Build, test and package exact source", TaskExecutionStatus.Success),
            Step(3, "Windows CI", "Build, test and package the Windows head on a Windows agent", TaskExecutionStatus.Skipped),
            Step(4, "Quality", "Produce quality evidence and evaluate its gate", TaskExecutionStatus.Success),
            Step(5, "Security", "Produce security evidence and evaluate its gate", TaskExecutionStatus.Pending));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var repository = new PipelineCoreRepository(db, clock, NullLogger.Instance, Substitute.For<IPipelineTaskLifecycle>());

        var progress = await repository.GetStageProgressAsync(RunId, TestContext.Current.CancellationToken);

        Assert.Contains("Windows CI", progress.Completed);
        Assert.All(Assert.Single(stages, stage => stage.Name == "Security").DependsOn, dependency => Assert.Contains(dependency, progress.Completed));
        Assert.DoesNotContain("Security", progress.Completed);
    }

    [Fact]
    public async Task WithAWindowsCiStillRunning_TheSecurityDependencyIsNotMet()
    {
        var (stages, _) = await ResolveAsync(windows: true);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
        await using var db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options, clock);
        db.PipelineStepRuns.AddRange(
            Step(1, "CI", "Build, test and package exact source", TaskExecutionStatus.Success),
            Step(2, "Windows CI", "Build, test and package the Windows head on a Windows agent", TaskExecutionStatus.Running),
            Step(3, "Quality", "Produce quality evidence and evaluate its gate", TaskExecutionStatus.Success));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var repository = new PipelineCoreRepository(db, clock, NullLogger.Instance, Substitute.For<IPipelineTaskLifecycle>());

        var progress = await repository.GetStageProgressAsync(RunId, TestContext.Current.CancellationToken);

        Assert.Contains("Quality", progress.Completed);
        Assert.DoesNotContain("Windows CI", progress.Completed);
        Assert.False(Assert.Single(stages, stage => stage.Name == "Security").DependsOn.All(progress.Completed.Contains));
    }

    private const int RunId = 7;

    private static PipelineStepRun Step(int id, string stage, string step, TaskExecutionStatus status) =>
        new() { Id = id, PipelineRunId = RunId, StageName = stage, StepName = step, Status = status };

    private static async Task<(List<PipelineStageDefinition> Stages, Dictionary<string, string> Variables)> ResolveAsync(bool windows)
    {
        var pipeline = $"""
            name: demo-candidate
            extends: application-candidate@1
            trigger: manual
            variables:
              APPLICATION_PREFIX: "demo"
              APPLICATION_CI_PIPELINE: "demo-ci"
              APPLICATION_QUALITY_PIPELINE: "demo-quality"
              APPLICATION_SECURITY_PIPELINE: "demo-security"
              APPLICATION_QA_PIPELINE: "demo-qa"
            {(windows ? "  APPLICATION_WINDOWS_CI_PIPELINE: \"demo-ci-windows\"" : string.Empty)}
            stages: []
            """;
        var definition = await ShippedTemplateResolution.ResolveAsync(
            "application-candidate", "application-candidate-v9.yaml", pipeline, []);
        return (YamlParsingHelper.FlattenJobs(definition), definition.Variables);
    }
}
