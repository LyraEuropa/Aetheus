// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Exceptions;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// O-34 (user order of 2026-12-13, repeated on 2026-12-15): application-candidate v8 names no agent system unless its
/// run asks for one. v6 and v7 defaulted agentOs, qualityAgentOs and securityAgentOs to linux, so every candidate and the
/// children it triggered were pinned to the Linux agent and Windows was reached only on demand. On any (the default) the
/// candidate's own stages go to any capable agent and nothing is handed down, so each child follows its own default
/// (any from the generic templates of O-34 on); linux and windows are handed down to the child as its agentOs.
/// </summary>
public sealed class CandidateV8TemplateAgentSystemTests
{
    private const string Security = "Security";
    private static readonly string[] Gates = ["CI", "Quality", Security];

    [Fact]
    public async Task ARunThatLeavesTheParametersAlone_NamesNoSystem_AndHandsNothingDown()
    {
        var (stages, variables) = await ResolveAsync([]);

        Assert.NotEmpty(stages);
        Assert.All(stages, stage => Assert.Null(RunnerDemands.EffectiveOs(stage.Os, stage.Demands)));
        Assert.All(stages.SelectMany(stage => Triggers(stage, variables)), trigger => Assert.Empty(trigger.Parameters));
        Assert.All(Gates, gate => Assert.Single(Triggers(Stage(stages, gate), variables)));
    }

    [Fact]
    public async Task ARunOnLinux_PinsTheCandidate_AndHandsLinuxToEveryGate()
    {
        var (stages, variables) = await ResolveAsync(new()
        {
            ["agentOs"] = "linux",
            ["qualityAgentOs"] = "linux",
            ["securityAgentOs"] = "linux"
        });

        Assert.All(stages, stage => Assert.Equal("linux", stage.Os));
        Assert.All(Gates, gate =>
            Assert.Equal("linux", Assert.Single(Triggers(Stage(stages, gate), variables)).Parameters["agentOs"]));
    }

    [Fact]
    public async Task ARunOnWindows_HandsWindowsToEveryGate()
    {
        var (stages, variables) = await ResolveAsync(new()
        {
            ["agentOs"] = "windows",
            ["qualityAgentOs"] = "windows",
            ["securityAgentOs"] = "windows"
        });

        Assert.All(stages, stage => Assert.Equal("windows", stage.Os));
        Assert.All(Gates, gate =>
            Assert.Equal("windows", Assert.Single(Triggers(Stage(stages, gate), variables)).Parameters["agentOs"]));
    }

    [Fact]
    public async Task ASecurityOnWindows_LeavesTheOtherGatesFree()
    {
        var (stages, variables) = await ResolveAsync(new() { ["securityAgentOs"] = "windows" });

        Assert.Empty(Assert.Single(Triggers(Stage(stages, "CI"), variables)).Parameters);
        Assert.Empty(Assert.Single(Triggers(Stage(stages, "Quality"), variables)).Parameters);
        Assert.Equal("windows", Assert.Single(Triggers(Stage(stages, Security), variables)).Parameters["agentOs"]);
        Assert.DoesNotContain("agentOs", Assert.Single(Triggers(Stage(stages, "QA"), variables)).Parameters.Keys);
    }

    [Fact]
    public async Task AnAgentSystemOutsideTheChoice_IsRefusedAtLaunch()
    {
        await Assert.ThrowsAsync<BadRequestException>(() => ResolveAsync(new() { ["agentOs"] = "macos" }));
    }

    private static List<PipelineStepDefinition> Triggers(PipelineStageDefinition stage, IReadOnlyDictionary<string, string> variables) =>
        [.. stage.Steps.Where(step => step.Type == "trigger" && ShippedTemplateResolution.Met(step.Condition, variables))];

    private static PipelineStageDefinition Stage(IEnumerable<PipelineStageDefinition> stages, string name) =>
        Assert.Single(stages, stage => stage.Name == name);

    private const string ProjectPipeline = """
        name: demo-candidate
        extends: application-candidate@1
        trigger: manual
        variables:
          APPLICATION_PREFIX: "demo"
          APPLICATION_CI_PIPELINE: "demo-ci"
          APPLICATION_QUALITY_PIPELINE: "demo-quality"
          APPLICATION_SECURITY_PIPELINE: "demo-security"
          APPLICATION_QA_PIPELINE: "demo-qa"
        stages: []
        """;

    private static async Task<(List<PipelineStageDefinition> Stages, Dictionary<string, string> Variables)> ResolveAsync(
        Dictionary<string, string> parameters)
    {
        var definition = await ShippedTemplateResolution.ResolveAsync(
            "application-candidate", "application-candidate-v8.yaml", ProjectPipeline, parameters);
        return (YamlParsingHelper.FlattenJobs(definition), definition.Variables);
    }
}
