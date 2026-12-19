// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Exceptions;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// PLAN-002 L6 (ADR-065): application-candidate v7 places the Security gate by its own parameter securityAgentOs, as v6
/// places the Quality gate by qualityAgentOs. A windows choice reaches the security child as its agentOs run parameter;
/// a run that leaves the three parameters alone hands nothing down, exactly as v6 did. QA stays on Linux (L7).
/// </summary>
public sealed class CandidateV7TemplateAgentSystemTests
{
    private const string Security = "Security";

    [Fact]
    public async Task ARunThatLeavesTheParametersAlone_HandsNothingDown_AsV6Did()
    {
        var (stages, variables) = await ResolveAsync([]);

        Assert.All(stages, stage => Assert.Equal("linux", stage.Os));
        Assert.All(stages.SelectMany(stage => Triggers(stage, variables)), trigger => Assert.Empty(trigger.Parameters));
        Assert.Equal("Produce security evidence and evaluate its gate", Assert.Single(Triggers(Stage(stages, Security), variables)).Name);
    }

    /// <summary>T3: everything on Windows, the security child included.</summary>
    [Fact]
    public async Task ARunOnWindows_HandsTheWindowsChoiceToTheSecurityChild()
    {
        var (stages, variables) = await ResolveAsync(new()
        {
            ["agentOs"] = "windows",
            ["qualityAgentOs"] = "windows",
            ["securityAgentOs"] = "windows"
        });

        Assert.All(stages, stage => Assert.Equal("windows", stage.Os));
        Assert.Equal("windows", Assert.Single(Triggers(Stage(stages, "CI"), variables)).Parameters["agentOs"]);
        Assert.Equal("windows", Assert.Single(Triggers(Stage(stages, "Quality"), variables)).Parameters["agentOs"]);
        Assert.Equal("windows", Assert.Single(Triggers(Stage(stages, Security), variables)).Parameters["agentOs"]);
    }

    /// <summary>T2 shape: the Security on Windows while the candidate, its CI and the QA stay on Linux.</summary>
    [Fact]
    public async Task ASecurityOnWindows_LeavesTheOtherChildrenOnLinux()
    {
        var (stages, variables) = await ResolveAsync(new() { ["securityAgentOs"] = "windows" });

        Assert.Empty(Assert.Single(Triggers(Stage(stages, "CI"), variables)).Parameters);
        Assert.Empty(Assert.Single(Triggers(Stage(stages, "Quality"), variables)).Parameters);
        Assert.Equal("windows", Assert.Single(Triggers(Stage(stages, Security), variables)).Parameters["agentOs"]);
        Assert.DoesNotContain("agentOs", Assert.Single(Triggers(Stage(stages, "QA"), variables)).Parameters.Keys);
    }

    [Fact]
    public async Task ASecurityAgentSystemOutsideTheChoice_IsRefusedAtLaunch()
    {
        await Assert.ThrowsAsync<BadRequestException>(() => ResolveAsync(new() { ["securityAgentOs"] = "macos" }));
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
            "application-candidate", "application-candidate-v7.yaml", ProjectPipeline, parameters);
        return (YamlParsingHelper.FlattenJobs(definition), definition.Variables);
    }
}
