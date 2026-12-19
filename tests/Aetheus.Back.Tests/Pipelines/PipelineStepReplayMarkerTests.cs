// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>O-31 (option C of 2026-12-13): the <c>replay_on_agent_restart</c> step marker is read from the YAML, off by
/// default, and refused (validation) or dropped (step run) where a replay could repeat an effect outside the run.</summary>
public sealed class PipelineStepReplayMarkerTests
{
    private static List<string> Errors(string yaml)
    {
        var definition = YamlParsingHelper.Deserializer.Deserialize<PipelineYamlDefinition>(yaml);
        List<string> errors = [];
        PipelineDefinitionValidator.ValidateStages(definition, errors, []);
        return errors;
    }

    private const string TestStage = """
        name: ci
        stages:
          - name: Test
            os: linux
            steps:
              - name: Unit tests
                shell: dotnet test
                replay_on_agent_restart: true
              - name: Lint
                shell: dotnet format --verify-no-changes
        """;

    [Fact]
    public void The_marker_is_read_from_the_yaml_and_is_off_by_default()
    {
        var definition = YamlParsingHelper.Deserializer.Deserialize<PipelineYamlDefinition>(TestStage);
        var steps = definition.Stages.Single().Steps;

        Assert.True(steps[0].ReplayOnAgentRestart);
        Assert.False(steps[1].ReplayOnAgentRestart);
        Assert.True(PipelineStepReplayMarker.IsEffective(steps[0], steps));
        Assert.False(PipelineStepReplayMarker.IsEffective(steps[1], steps));
        Assert.Empty(Errors(TestStage));
    }

    [Fact]
    public void A_deploy_step_cannot_be_marked()
    {
        var errors = Errors("""
            name: deploy
            stages:
              - name: Deploy
                steps:
                  - name: Deploy web
                    type: deploy
                    replay_on_agent_restart: true
            """);

        Assert.Contains(errors, error => error.Contains("replay_on_agent_restart", StringComparison.Ordinal));
    }

    [Fact]
    public void A_shell_step_of_a_stage_that_deploys_cannot_be_marked_nor_replayed()
    {
        const string yaml = """
            name: deploy
            stages:
              - name: Deploy
                steps:
                  - name: Prepare host
                    shell: ./prepare.sh
                    replay_on_agent_restart: true
                  - name: Deploy web
                    type: deploy
            """;
        var steps = YamlParsingHelper.Deserializer.Deserialize<PipelineYamlDefinition>(yaml).Stages.Single().Steps;

        Assert.Contains(Errors(yaml), error => error.Contains("stage that deploys", StringComparison.Ordinal));
        Assert.False(PipelineStepReplayMarker.IsEffective(steps[0], steps));
    }

    [Theory]
    [InlineData("release")]
    [InlineData("bluegreen-switch")]
    [InlineData("trigger")]
    [InlineData("apache-config")]
    [InlineData("advance-branch")]
    public void A_step_of_a_deployment_kind_is_never_replayed(string type)
    {
        var step = new PipelineStepDefinition { Name = "x", Type = type, ReplayOnAgentRestart = true };

        Assert.False(PipelineStepReplayMarker.IsEffective(step, [step]));
    }
}
