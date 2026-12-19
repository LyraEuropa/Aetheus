// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Exceptions;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// O-16 (ADR-064, "Pipelines sur les deux agents"): application-candidate v6 places its own stages and the CI it triggers
/// by agentOs, the Quality gate by qualityAgentOs, and keeps Security and QA on Linux. A Windows choice reaches the child
/// pipeline as its agentOs run parameter; a run that leaves both alone hands nothing down, exactly as v5 did. The project
/// pipeline is written as Portfolio's, resolved by the real resolver, and the trigger steps' conditions are evaluated on
/// the run's variables as the dispatcher does.
/// </summary>
public sealed class CandidateTemplateAgentSystemTests
{
    private const string Ci = "CI";
    private const string Quality = "Quality";

    [Fact]
    public async Task ARunThatLeavesBothParametersAlone_RunsOnLinux_AndTriggersItsChildrenAsV5Did()
    {
        var (stages, variables) = await ResolveAsync([]);

        Assert.All(stages, stage => Assert.Equal("linux", stage.Os));
        Assert.All(stages.SelectMany(stage => Triggers(stage, variables)), trigger => Assert.Empty(trigger.Parameters));
        Assert.Equal("Build, test and package exact source", Assert.Single(Triggers(Stage(stages, Ci), variables)).Name);
        Assert.Equal("Produce quality evidence and evaluate its gate", Assert.Single(Triggers(Stage(stages, Quality), variables)).Name);
    }

    /// <summary>T1: the candidate's own stages and its CI on Windows; the Quality on Windows too when asked.</summary>
    [Fact]
    public async Task ARunOnWindows_PlacesItsStagesAndItsCiOnWindows()
    {
        var (stages, variables) = await ResolveAsync(new() { ["agentOs"] = "windows", ["qualityAgentOs"] = "windows" });

        Assert.All(stages, stage => Assert.Equal("windows", stage.Os));
        Assert.Equal("windows", Assert.Single(Triggers(Stage(stages, Ci), variables)).Parameters["agentOs"]);
        Assert.Equal("windows", Assert.Single(Triggers(Stage(stages, Quality), variables)).Parameters["agentOs"]);
    }

    /// <summary>T2: the candidate and its CI on Linux, the Quality on Windows beside the QA on Linux (both start when the
    /// CI has finished).</summary>
    [Fact]
    public async Task AQualityOnWindows_RunsBesideTheQaOnLinux()
    {
        var (stages, variables) = await ResolveAsync(new() { ["qualityAgentOs"] = "windows" });

        Assert.All(stages, stage => Assert.Equal("linux", stage.Os));
        Assert.Empty(Assert.Single(Triggers(Stage(stages, Ci), variables)).Parameters);
        Assert.Equal("windows", Assert.Single(Triggers(Stage(stages, Quality), variables)).Parameters["agentOs"]);
        Assert.Equal(Stage(stages, Quality).DependsOn, Stage(stages, "QA").DependsOn);
    }

    /// <summary>Security and QA have no Windows path (ADR-064): whatever the run chooses, their children get no agent
    /// system and run on a Linux agent.</summary>
    [Theory]
    [InlineData("linux", "linux")]
    [InlineData("windows", "windows")]
    [InlineData("linux", "windows")]
    public async Task SecurityAndQa_NeverHandDownAWindowsChoice(string agentOs, string qualityAgentOs)
    {
        var (stages, variables) = await ResolveAsync(new() { ["agentOs"] = agentOs, ["qualityAgentOs"] = qualityAgentOs });

        Assert.Empty(Assert.Single(Triggers(Stage(stages, "Security"), variables)).Parameters);
        Assert.DoesNotContain("agentOs", Assert.Single(Triggers(Stage(stages, "QA"), variables)).Parameters.Keys);
    }

    [Theory]
    [InlineData("agentOs")]
    [InlineData("qualityAgentOs")]
    public async Task AnAgentSystemOutsideTheChoice_IsRefusedAtLaunch(string parameter)
    {
        await Assert.ThrowsAsync<BadRequestException>(() => ResolveAsync(new() { [parameter] = "macos" }));
    }

    /// <summary>The trigger steps of the stage that run on these variables: exactly one per stage.</summary>
    private static List<PipelineStepDefinition> Triggers(PipelineStageDefinition stage, IReadOnlyDictionary<string, string> variables) =>
        [.. stage.Steps.Where(step => step.Type == "trigger" && ShippedTemplateResolution.Met(step.Condition, variables))];

    private static PipelineStageDefinition Stage(IEnumerable<PipelineStageDefinition> stages, string name) =>
        Assert.Single(stages, stage => stage.Name == name);

    /// <summary>Portfolio's candidate pipeline, on the version that brings the agent systems.</summary>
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
            "application-candidate", "application-candidate-v6.yaml", ProjectPipeline, parameters);
        return (YamlParsingHelper.FlattenJobs(definition), definition.Variables);
    }
}
