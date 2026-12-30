// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Exceptions;
using Aetheus.Back.Services;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// O-16 (ADR-064, "Pipelines sur les deux agents"): the generic CI runs on the agent system its run chooses. A project
/// pipeline written as the wizard writes it is resolved by the real <see cref="PipelineTemplateResolver"/>, flattened,
/// and each step's condition evaluated as the dispatcher does with the AGENT_PLATFORM of the agent the stage landed on.
/// </summary>
public sealed class CiTemplateAgentSystemTests
{
    private const int OrganizationId = 3;
    private const string WindowsSuffix = " (Windows)";

    /// <summary>O-34 (user order of 2026-12-13): a run that leaves the parameter alone names no system, so each stage goes
    /// to an online agent that can take it, Linux or Windows, by the fair choice; Windows was reached only on demand.</summary>
    [Fact]
    public async Task ARunThatLeavesTheParameterAlone_NamesNoSystemForAnyStage()
    {
        var stages = await ResolveStagesAsync(ProjectPipeline(), new Dictionary<string, string>());

        Assert.NotEmpty(stages);
        Assert.All(stages, stage => Assert.Null(RunnerDemands.EffectiveOs(stage.Os, stage.Demands)));
    }

    [Fact]
    public async Task ARunOnLinux_PlacesEveryStageOnLinux()
    {
        var stages = await ResolveStagesAsync(ProjectPipeline(), new Dictionary<string, string> { ["agentOs"] = "linux" });

        Assert.NotEmpty(stages);
        Assert.All(stages, stage => Assert.Equal("linux", stage.Os));
    }

    [Fact]
    public async Task ARunOnWindows_PlacesEveryStageOnWindows()
    {
        var stages = await ResolveStagesAsync(ProjectPipeline(), new Dictionary<string, string> { ["agentOs"] = "windows" });

        Assert.All(stages, stage => Assert.Equal("windows", stage.Os));
    }

    [Fact]
    public async Task APipelineTheWizardWroteForWindows_DefaultsItsRunsToWindows()
    {
        var stages = await ResolveStagesAsync(ProjectPipeline(WindowsDefault), new Dictionary<string, string>());

        Assert.All(stages, stage => Assert.Equal("windows", stage.Os));
    }

    [Fact]
    public async Task AnAgentSystemOutsideTheChoice_IsRefusedAtLaunch()
    {
        await Assert.ThrowsAsync<BadRequestException>(() =>
            ResolveStagesAsync(ProjectPipeline(), new Dictionary<string, string> { ["agentOs"] = "macos" }));
    }

    /// <summary>On a Linux agent the run executes the steps it executed before O-16, each once; on a Windows agent each
    /// POSIX step gives way to its "(Windows)" twin, and the typed steps (functions, artifacts) run on both.</summary>
    [Theory]
    [InlineData("Linux")]
    [InlineData("Windows")]
    public async Task OnEachAgent_ExactlyOneStepOfEachTwinPairRuns(string platform)
    {
        var stages = await ResolveStagesAsync(ProjectPipeline(), new Dictionary<string, string> { ["agentOs"] = platform.ToLowerInvariant() });
        var variables = new Dictionary<string, string> { ["AGENT_PLATFORM"] = platform };
        var pairs = stages.SelectMany(stage => stage.Steps)
            .Where(step => step.Name.EndsWith(WindowsSuffix, StringComparison.Ordinal))
            .Select(twin => (
                Linux: Assert.Single(stages.SelectMany(stage => stage.Steps), step => step.Name + WindowsSuffix == twin.Name),
                Windows: twin))
            .ToList();

        Assert.Equal(11, pairs.Count);
        Assert.All(pairs, pair =>
        {
            Assert.Equal(platform == "Linux", Runs(pair.Linux, variables));
            Assert.Equal(platform == "Windows", Runs(pair.Windows, variables));
        });
    }

    private static bool Runs(PipelineStepDefinition step, IReadOnlyDictionary<string, string> variables) =>
        PipelineConditionEvaluator.Evaluate(step.Condition, variables, previousStageFailed: false).Met;

    /// <summary>A stage that can run at all on a Windows agent: met after a success or after a failure (the hang dumps),
    /// with the Node tests switched on or off as the Windows twin of "Find Node tests" publishes them.</summary>
    private static bool Reachable(PipelineStageDefinition stage, IReadOnlyDictionary<string, string> variables) =>
        PipelineConditionEvaluator.Evaluate(stage.Condition, variables, previousStageFailed: false).Met
        || PipelineConditionEvaluator.Evaluate(stage.Condition, variables, previousStageFailed: true).Met;

    /// <summary>Every shell step of a stage that can land on Windows has its Windows twin, and no Linux shell step
    /// is left to run under PowerShell, where its POSIX commands would fail, with or without Node built-in tests.</summary>
    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    public async Task EveryShellStep_HasAWindowsTwin(string nodeTestsNeeded)
    {
        var stages = await ResolveStagesAsync(ProjectPipeline(), new Dictionary<string, string> { ["agentOs"] = "windows" });
        var windows = new Dictionary<string, string> { ["AGENT_PLATFORM"] = "Windows", ["APPLICATION_NODE_TESTS_NEEDED"] = nodeTestsNeeded };

        var linuxShellStepsRunningOnWindows = stages
            .Where(stage => Reachable(stage, windows))
            // A container stage runs its POSIX steps in its Linux image through the agent's Docker, on both systems (ADR-065).
            .Where(stage => stage.Isolation?.IsContainer != true)
            .SelectMany(stage => stage.Steps.Select(step => (Stage: stage, Step: step)))
            .Where(item => !string.IsNullOrWhiteSpace(item.Step.Shell) && !item.Step.Name.EndsWith(WindowsSuffix, StringComparison.Ordinal))
            .Where(item => PipelineConditionEvaluator.Evaluate(item.Step.Condition, windows, previousStageFailed: false).Met)
            .Select(item => $"{item.Stage.Name}/{item.Step.Name}")
            .ToList();

        Assert.Empty(linuxShellStepsRunningOnWindows);
    }

    /// <summary>The backend rewrites a "&amp;&amp;" of a Windows step for PowerShell; inside a twin it would reach the
    /// bash text. The command the Windows agent receives is the twin exactly, apart from the workspace prelude.</summary>
    [Fact]
    public async Task TheWindowsCommands_AreNotRewrittenForPowerShell()
    {
        var stages = await ResolveStagesAsync(ProjectPipeline(), new Dictionary<string, string> { ["agentOs"] = "windows" });
        var twins = stages.SelectMany(stage => stage.Steps).Where(step => step.Name.EndsWith(WindowsSuffix, StringComparison.Ordinal)).ToList();
        var variables = new Dictionary<string, string>
        {
            ["WORKSPACE"] = @"C:\w\1\s",
            ["BUILD_SOURCEVERSION"] = new string('a', 40),
            ["APPLICATION_HAS_FRONTEND"] = "true",
            ["APPLICATION_HAS_BACKEND"] = "true",
            ["APPLICATION_HAS_DATABASE"] = "false"
        };

        Assert.Equal(11, twins.Count);
        Assert.All(twins, twin =>
        {
            var command = PipelineCommandBuilder.BuildStepCommand(twin, variables, isWindows: true);
            Assert.DoesNotContain("$LASTEXITCODE -ne 0", command, StringComparison.Ordinal);
            Assert.EndsWith("exit $status", command.TrimEnd(), StringComparison.Ordinal);
        });
    }

    /// <summary>The launch preview reads the stages before the launch substitutes the parameters: it must look for a
    /// runner of the chosen system, not for any runner.</summary>
    [Fact]
    public void TheLaunchPreview_ReadsTheAgentSystemFromTheParameter()
    {
        var stage = new PipelineStageDefinition { Name = "Build", Os = "${{ parameters.agentOs }}" };
        var variables = new Dictionary<string, string> { ["parameters.agentOs"] = "windows" };

        var preview = PipelineStageTargetParameters.Resolve(stage, variables, []);
        var chained = PipelineStageTargetParameters.WithParameterTargets(stage, variables);

        Assert.Equal("windows", preview.Stage.Os);
        Assert.False(preview.HasUnresolvedExpression);
        Assert.Equal("windows", chained.Os);
    }

    private const string WindowsDefault = """
        parameters:
          - name: agentOs
            type: choice
            allowed_values: [linux, windows]
            default: windows
        """;

    private static string ProjectPipeline(string parameters = "") => $"""
        name: demo-application-ci
        extends: application-ci@1
        trigger: manual
        {parameters}
        variables:
          APPLICATION_PREFIX: "demo"
        stages: []
        """;

    private static async Task<List<PipelineStageDefinition>> ResolveStagesAsync(
        string pipeline, Dictionary<string, string> parameters)
    {
        var repository = Substitute.For<IPipelineTemplateRepository>();
        repository.FindTemplateByNameAsync("application-ci", OrganizationId, Arg.Any<CancellationToken>()).Returns(new PipelineTemplate
        {
            Id = 41,
            Name = "application-ci",
            OrganizationId = OrganizationId,
            LatestVersion = 1,
            Versions = [new PipelineTemplateVersion { Version = 1, YamlContent = DeliveryTemplateCatalog.ReadResource("generic/application-ci.yaml") }]
        });
        var resolution = await new PipelineTemplateResolver(repository)
            .ResolveAsync(pipeline, OrganizationId, parameters, TestContext.Current.CancellationToken);
        return YamlParsingHelper.FlattenJobs(resolution.Definition);
    }
}
