// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Exceptions;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// O-16 (ADR-064, "Pipelines sur les deux agents"): the generic quality runs on the agent system its run chooses, as the
/// generic CI does. A project pipeline written as Portfolio's is resolved by the real resolver and its conditions are
/// evaluated with the AGENT_PLATFORM of the agent the stage landed on.
/// </summary>
public sealed class QualityTemplateAgentSystemTests
{
    private const string WindowsSuffix = " (Windows)";
    private static readonly string[] DuplicationStages = ["Install duplication detector", "Check duplication"];

    [Fact]
    public async Task ARunThatLeavesTheParameterAlone_NamesNoSystem_AndMeasuresTheDuplication()
    {
        var (stages, variables) = await ResolveAsync([]);

        // O-34: no system named, each stage goes to an agent that can take it (the duplication containers need Docker).
        Assert.All(stages, stage => Assert.Null(RunnerDemands.EffectiveOs(stage.Os, stage.Demands)));
        Assert.All(DuplicationStages, name =>
            Assert.True(ShippedTemplateResolution.Met(Assert.Single(stages, stage => stage.Name == name).Condition, variables)));
        Assert.DoesNotContain(stages, stage => stage.Name == "Duplication on Windows");
    }

    [Fact]
    public async Task ARunOnLinux_PlacesEveryStageOnLinux()
    {
        var (stages, _) = await ResolveAsync(new() { ["agentOs"] = "linux" });

        Assert.All(stages, stage => Assert.Equal("linux", stage.Os));
    }

    /// <summary>PLAN-002 L5 (ADR-065): on windows the duplication is measured too, by the same jscpd in the same Linux
    /// container, through the agent's Docker; it was skipped and listed as missing (ADR-064).</summary>
    [Fact]
    public async Task ARunOnWindows_PlacesEveryStageOnWindows_AndMeasuresTheDuplicationInItsLinuxContainer()
    {
        var (stages, variables) = await ResolveAsync(new() { ["agentOs"] = "windows" });

        Assert.All(stages, stage => Assert.Equal("windows", stage.Os));
        Assert.All(DuplicationStages, name =>
        {
            var stage = Stage(stages, name);
            Assert.True(ShippedTemplateResolution.Met(stage.Condition, variables));
            Assert.True(stage.Isolation?.IsContainer);
        });
        Assert.DoesNotContain(stages, stage => stage.Name == "Duplication on Windows");
        Assert.Contains("Check duplication", Stage(stages, "Grade quality").DependsOn);
    }

    [Fact]
    public async Task AnAgentSystemOutsideTheChoice_IsRefusedAtLaunch()
    {
        await Assert.ThrowsAsync<BadRequestException>(() => ResolveAsync(new() { ["agentOs"] = "macos" }));
    }

    /// <summary>On a Linux agent the run executes the steps it executed before O-16, each once; on a Windows agent each
    /// POSIX step gives way to its "(Windows)" twin.</summary>
    [Theory]
    [InlineData("Linux")]
    [InlineData("Windows")]
    public async Task OnEachAgent_ExactlyOneStepOfEachTwinPairRuns(string platform)
    {
        var (stages, _) = await ResolveAsync(new() { ["agentOs"] = platform.ToLowerInvariant() });
        var variables = new Dictionary<string, string> { ["AGENT_PLATFORM"] = platform };
        var steps = stages.SelectMany(stage => stage.Steps).ToList();
        var pairs = steps
            .Where(step => step.Name.EndsWith(WindowsSuffix, StringComparison.Ordinal))
            .Select(twin => (Linux: Assert.Single(steps, step => step.Name + WindowsSuffix == twin.Name), Windows: twin))
            .ToList();

        // The SDK manifest, the project quality commands, the JavaScript scope (FireHistory, 2026-12-13) and the check that the
        // agent publishes the build warnings (ADR-067).
        Assert.Equal(4, pairs.Count);
        Assert.All(pairs, pair =>
        {
            Assert.Equal(platform == "Linux", ShippedTemplateResolution.Met(pair.Linux.Condition, variables));
            Assert.Equal(platform == "Windows", ShippedTemplateResolution.Met(pair.Windows.Condition, variables));
            Assert.Equal(pair.Linux.Outputs, pair.Windows.Outputs);
        });
    }

    /// <summary>No POSIX shell step of a stage that runs on Windows is left to PowerShell, whatever the source holds
    /// (a pinned SDK or not, a coverage report or not). The only container stages are the duplication ones, whose
    /// shell runs in their Linux image (ADR-065).</summary>
    [Theory]
    [InlineData("false", "false")]
    [InlineData("true", "true")]
    public async Task OnWindows_EveryShellStepThatRunsIsAWindowsStep(string sdkNeeded, string coverage)
    {
        var (stages, variables) = await ResolveAsync(new() { ["agentOs"] = "windows" });
        var windows = new Dictionary<string, string>(variables)
        {
            ["AGENT_PLATFORM"] = "Windows",
            ["APPLICATION_DOTNET_SDK_NEEDED"] = sdkNeeded,
            ["APPLICATION_QUALITY_COVERAGE_REPORT"] = coverage,
            ["HAS_DOTNET"] = "true"
        };

        var posixStepsOnWindows = stages
            .Where(stage => ShippedTemplateResolution.Met(stage.Condition, windows) && stage.Isolation?.IsContainer != true)
            .SelectMany(stage => stage.Steps.Select(step => (Stage: stage, Step: step)))
            .Where(item => !string.IsNullOrWhiteSpace(item.Step.Shell) && !item.Step.Name.EndsWith(WindowsSuffix, StringComparison.Ordinal))
            .Where(item => ShippedTemplateResolution.Met(item.Step.Condition, windows))
            .Select(item => $"{item.Stage.Name}/{item.Step.Name}")
            .ToList();

        Assert.Empty(posixStepsOnWindows);
        Assert.Equal(DuplicationStages, stages
            .Where(stage => stage.Isolation?.IsContainer == true && ShippedTemplateResolution.Met(stage.Condition, windows))
            .Select(stage => stage.Name));
    }

    /// <summary>The backend rewrites a "&amp;&amp;" of a Windows step for PowerShell; inside a twin it would reach the
    /// bash text. The command the Windows agent receives ends with the twin's own exit, and each twin is several lines,
    /// so the agent reads it as a script, not as a single command its allow-list would check.</summary>
    [Fact]
    public async Task TheWindowsCommands_AreNotRewrittenForPowerShell()
    {
        var (stages, _) = await ResolveAsync(new() { ["agentOs"] = "windows" });
        var windowsSteps = stages.SelectMany(stage => stage.Steps)
            .Where(step => step.Name.EndsWith(WindowsSuffix, StringComparison.Ordinal)).ToList();
        var variables = new Dictionary<string, string> { ["WORKSPACE"] = @"C:\w\1\s", ["BUILD_SOURCEVERSION"] = new string('a', 40) };

        Assert.Equal(4, windowsSteps.Count);
        Assert.All(windowsSteps, step =>
        {
            var command = PipelineCommandBuilder.BuildStepCommand(step, variables, isWindows: true);
            Assert.DoesNotContain("$LASTEXITCODE -ne 0", command, StringComparison.Ordinal);
            Assert.Contains('\n', step.Shell!.Trim());
        });
    }

    private static PipelineStageDefinition Stage(IEnumerable<PipelineStageDefinition> stages, string name) =>
        Assert.Single(stages, stage => stage.Name == name);

    /// <summary>Portfolio's quality pipeline, which removes the lint stages its .NET source does not need.</summary>
    private const string ProjectPipeline = """
        name: demo-quality
        extends: application-quality@1
        trigger: manual
        variables:
          APPLICATION_PREFIX: "demo"
          APPLICATION_CI_PIPELINE: "demo-ci"
        stages:
          - name: Publish lint
            remove: true
          - name: Lint source
            remove: true
        """;

    private static async Task<(List<PipelineStageDefinition> Stages, Dictionary<string, string> Variables)> ResolveAsync(
        Dictionary<string, string> parameters)
    {
        var definition = await ShippedTemplateResolution.ResolveAsync(
            "application-quality", "generic/application-quality.yaml", ProjectPipeline, parameters);
        return (YamlParsingHelper.FlattenJobs(definition), definition.Variables);
    }
}
