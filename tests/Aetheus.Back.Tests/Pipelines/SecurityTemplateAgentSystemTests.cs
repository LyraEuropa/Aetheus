// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Exceptions;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// PLAN-002 L5 (ADR-065): the generic security templates run on the agent system their run chooses, as the CI and the
/// quality do (ADR-064). Their scanners are the same Linux containers on both systems (OpenGrep's verified binary
/// included), so a Windows run only needs the agent's Docker, which placement checks; their POSIX shell steps have
/// "(Windows)" twins run by Git for Windows' bash. Resolved by the real resolver; conditions evaluated as the dispatcher does.
/// </summary>
public sealed class SecurityTemplateAgentSystemTests
{
    private const string WindowsSuffix = " (Windows)";

    public static TheoryData<string> Templates => new() { "application-security", "application-security-external", "application-security-history" };

    [Theory]
    [MemberData(nameof(Templates))]
    public async Task ARunThatLeavesTheParameterAlone_NamesNoSystem_ScannersOnADockerAgent(string template)
    {
        var (stages, _) = await ResolveAsync(template, []);

        // O-34: no system named; the scanner stages still need Docker, so they go to an agent that reports it.
        Assert.All(stages, stage => Assert.Null(RunnerDemands.EffectiveOs(stage.Os, stage.Demands)));
        Assert.Contains(stages, stage => PipelineStageDockerNeeds.FirstScannerStep(stage) is not null);
    }

    [Theory]
    [MemberData(nameof(Templates))]
    public async Task ARunOnLinux_PlacesEveryStageOnLinux(string template)
    {
        var (stages, _) = await ResolveAsync(template, new() { ["agentOs"] = "linux" });

        Assert.All(stages, stage => Assert.Equal("linux", stage.Os));
    }

    [Theory]
    [MemberData(nameof(Templates))]
    public async Task ARunOnWindows_PlacesEveryStageOnWindows_ScannersIncluded(string template)
    {
        var (stages, _) = await ResolveAsync(template, new() { ["agentOs"] = "windows" });

        Assert.All(stages, stage => Assert.Equal("windows", stage.Os));
        Assert.Contains(stages, stage => PipelineStageDockerNeeds.FirstScannerStep(stage) is not null);
    }

    [Theory]
    [MemberData(nameof(Templates))]
    public async Task AnAgentSystemOutsideTheChoice_IsRefusedAtLaunch(string template)
    {
        await Assert.ThrowsAsync<BadRequestException>(() => ResolveAsync(template, new() { ["agentOs"] = "macos" }));
    }

    /// <summary>On a Linux agent the run executes the steps it executed before, each once; on a Windows agent each POSIX
    /// step gives way to its "(Windows)" twin, with the same outputs.</summary>
    [Theory]
    [InlineData("Linux")]
    [InlineData("Windows")]
    public async Task OnEachAgent_ExactlyOneStepOfEachTwinPairRuns(string platform)
    {
        var (stages, _) = await ResolveAsync("application-security", new() { ["agentOs"] = platform.ToLowerInvariant() });
        var variables = new Dictionary<string, string> { ["AGENT_PLATFORM"] = platform };
        var steps = stages.SelectMany(stage => stage.Steps).ToList();
        var pairs = steps
            .Where(step => step.Name.EndsWith(WindowsSuffix, StringComparison.Ordinal))
            .Select(twin => (Linux: Assert.Single(steps, step => step.Name + WindowsSuffix == twin.Name), Windows: twin))
            .ToList();

        Assert.Equal(3, pairs.Count);
        Assert.All(pairs, pair =>
        {
            Assert.Equal(platform == "Linux", ShippedTemplateResolution.Met(pair.Linux.Condition, variables));
            Assert.Equal(platform == "Windows", ShippedTemplateResolution.Met(pair.Windows.Condition, variables));
            Assert.Equal(pair.Linux.Outputs, pair.Windows.Outputs);
            Assert.Equal(pair.Linux.WorkingDirectory, pair.Windows.WorkingDirectory);
        });
    }

    /// <summary>No POSIX shell step that runs on Windows is left to PowerShell, with or without images or a desktop runtime to check, and the
    /// twins are scripts the backend does not rewrite for PowerShell.</summary>
    [Theory]
    [InlineData("false", "false")]
    [InlineData("true", "false")]
    [InlineData("false", "true")]
    public async Task OnWindows_EveryShellStepThatRunsIsAWindowsStep(string hasImages, string hasDesktopInstaller)
    {
        var (stages, variables) = await ResolveAsync("application-security", new() { ["agentOs"] = "windows" });
        var windows = new Dictionary<string, string>(variables)
        {
            ["AGENT_PLATFORM"] = "Windows",
            ["APPLICATION_HAS_IMAGES"] = hasImages,
            ["APPLICATION_HAS_DESKTOP_INSTALLER"] = hasDesktopInstaller
        };

        var running = stages
            .Where(stage => ShippedTemplateResolution.Met(stage.Condition, windows))
            .SelectMany(stage => stage.Steps)
            .Where(step => !string.IsNullOrWhiteSpace(step.Shell) && ShippedTemplateResolution.Met(step.Condition, windows))
            .ToList();

        Assert.NotEmpty(running);
        Assert.All(running, step =>
        {
            Assert.EndsWith(WindowsSuffix, step.Name, StringComparison.Ordinal);
            var command = PipelineCommandBuilder.BuildStepCommand(
                step, new Dictionary<string, string> { ["WORKSPACE"] = @"C:\w\1\s" }, isWindows: true);
            Assert.DoesNotContain("$LASTEXITCODE -ne 0", command, StringComparison.Ordinal);
        });
    }

    private static async Task<(List<PipelineStageDefinition> Stages, Dictionary<string, string> Variables)> ResolveAsync(
        string template, Dictionary<string, string> parameters)
    {
        var pipeline = $"""
            name: demo-security
            extends: {template}@1
            trigger: manual
            variables:
              APPLICATION_CI_PIPELINE: "demo-ci"
            stages: []
            """;
        var definition = await ShippedTemplateResolution.ResolveAsync(template, $"generic/{template}.yaml", pipeline, parameters);
        return (YamlParsingHelper.FlattenJobs(definition), definition.Variables);
    }
}
