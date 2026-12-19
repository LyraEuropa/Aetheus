// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;
using Aetheus.Shared.Components.Pipelines;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>The wizard run again over a candidate it generated in a first pass with QA and production unticked (observed in
/// production on 2026-11-21): the merge switches on what the new choices tick, names the pipelines that now exist and adds the
/// deployment chain, and keeps every other key, comment and variable of the pipeline as written.</summary>
public sealed class PipelineSetupReconcileYamlEditorTests
{
    // LF whatever the checkout: the raw literal takes the line endings of this file, which a Windows checkout turns into CRLF.
    private static readonly string FirstPassCandidate = """
        name: oe-candidate
        extends: application-candidate@5
        trigger: manual
        source_branch: "develop"
        variables:
          APPLICATION_PREFIX: "oe"
          APPLICATION_QUALITY_ENABLED: "true"
          APPLICATION_QA_ENABLED: "false"
          APPLICATION_QA_EXTENDED_ENABLED: "false"
          APPLICATION_QUALITY_PIPELINE: "oe-quality"
          MY_CUSTOM_VARIABLE: "kept"   # added by hand
        stages: []
        """.ReplaceLineEndings("\n");

    private static PipelineSetupReconcileTarget Target(string? deploy = "oe-deploy-prod") => new()
    {
        PipelineName = "oe-candidate",
        TemplateName = "application-candidate",
        EnabledFlags = ["APPLICATION_QA_ENABLED"],
        Variables =
        [
            new() { Name = "APPLICATION_QUALITY_PIPELINE", Value = "oe-quality" },
            new() { Name = "APPLICATION_QA_PIPELINE", Value = "oe-qa" },
            new() { Name = "APPLICATION_DEPLOY_PIPELINE", Value = "oe-deploy-prod" }
        ],
        DeployAfterSuccess = deploy
    };

    private static PipelineYamlDefinition Parse(string yaml) =>
        YamlParsingHelper.ParseAndValidate(yaml, NullLogger.Instance) ?? throw new InvalidOperationException("The edited YAML does not parse.");

    [Fact]
    public void ACandidateOfAFirstPass_GetsTheQaFlag_TheNamesOfTheNewPipelines_AndTheDeploymentChain()
    {
        var edit = PipelineSetupReconcileYamlEditor.Apply(FirstPassCandidate, Target());

        Assert.True(edit.Succeeded, edit.Error);
        var definition = Parse(edit.Yaml!);
        Assert.Equal("true", definition.Variables["APPLICATION_QA_ENABLED"]);
        Assert.Equal("oe-qa", definition.Variables["APPLICATION_QA_PIPELINE"]);
        Assert.Equal("oe-deploy-prod", definition.Variables["APPLICATION_DEPLOY_PIPELINE"]);
        var chain = Assert.Single(definition.OnSuccess);
        Assert.Equal("oe-deploy-prod", chain.Pipeline);
        Assert.Equal("latest", chain.Release);
        Assert.Equal(
            ["EnableFlag:APPLICATION_QA_ENABLED", "SetVariable:APPLICATION_QA_PIPELINE", "SetVariable:APPLICATION_DEPLOY_PIPELINE", "AddOnSuccess:oe-deploy-prod"],
            edit.Changes.Select(change => $"{change.Kind}:{change.Name}"));
    }

    [Fact]
    public void WhatTheUserAdded_IsKept_ByteForByte()
    {
        var edit = PipelineSetupReconcileYamlEditor.Apply(FirstPassCandidate, Target());

        Assert.Contains("  MY_CUSTOM_VARIABLE: \"kept\"   # added by hand\n", edit.Yaml, StringComparison.Ordinal);
        Assert.Contains("  APPLICATION_QUALITY_ENABLED: \"true\"\n", edit.Yaml, StringComparison.Ordinal);
        Assert.Contains("source_branch: \"develop\"\n", edit.Yaml, StringComparison.Ordinal);
        Assert.EndsWith("stages: []", edit.Yaml, StringComparison.Ordinal);
    }

    [Fact]
    public void AFlagTheChoicesLeaveOff_IsNeverSwitchedOff_AndANameTheUserTyped_IsKept()
    {
        var yaml = FirstPassCandidate.Replace("APPLICATION_QA_ENABLED: \"false\"", "APPLICATION_QA_ENABLED: \"true\"", StringComparison.Ordinal)
            .Replace("APPLICATION_QUALITY_PIPELINE: \"oe-quality\"", "APPLICATION_QUALITY_PIPELINE: \"my-own-quality\"", StringComparison.Ordinal);
        var target = Target() with { EnabledFlags = [], DeployAfterSuccess = null };

        var edit = PipelineSetupReconcileYamlEditor.Apply(yaml, target);

        var definition = Parse(edit.Yaml!);
        Assert.Equal("true", definition.Variables["APPLICATION_QA_ENABLED"]);
        Assert.Equal("false", definition.Variables["APPLICATION_QA_EXTENDED_ENABLED"]);
        Assert.Equal("my-own-quality", definition.Variables["APPLICATION_QUALITY_PIPELINE"]);
        Assert.Empty(definition.OnSuccess);
    }

    [Fact]
    public void AnOnSuccessEntryOfTheUser_IsKept_AndTheDeploymentIsAppended_Once()
    {
        var yaml = FirstPassCandidate.Replace(
            "variables:", "on_success:\n  - pipeline: notify-team\n    release: latest\nvariables:", StringComparison.Ordinal);

        var edit = PipelineSetupReconcileYamlEditor.Apply(yaml, Target());
        var again = PipelineSetupReconcileYamlEditor.Apply(edit.Yaml, Target());

        Assert.Equal(["notify-team", "oe-deploy-prod"], Parse(edit.Yaml!).OnSuccess.Select(trigger => trigger.Pipeline));
        Assert.True(again.Succeeded);
        Assert.False(again.Changed);
        Assert.Equal(edit.Yaml, again.Yaml);
    }

    [Fact]
    public void AnAlreadyConformingPipeline_IsUnchanged()
    {
        var first = PipelineSetupReconcileYamlEditor.Apply(FirstPassCandidate, Target());

        var second = PipelineSetupReconcileYamlEditor.Apply(first.Yaml, Target());

        Assert.False(second.Changed);
        Assert.Equal(first.Yaml, second.Yaml);
    }

    [Fact]
    public void AVariablesBlockWrittenAsAFlowMapping_IsRefused_NotGuessed()
    {
        var yaml = "name: oe-candidate\nextends: application-candidate@5\nvariables: { APPLICATION_QA_ENABLED: \"false\" }\nstages: []\n";

        var edit = PipelineSetupReconcileYamlEditor.Apply(yaml, Target());

        Assert.False(edit.Succeeded);
        Assert.Null(edit.Yaml);
        Assert.Contains("variables", edit.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void ADocumentWithNoVariablesBlock_GetsOne()
    {
        var yaml = "name: oe-candidate\nextends: application-candidate@5\ntrigger: manual\n";

        var edit = PipelineSetupReconcileYamlEditor.Apply(yaml, Target());

        Assert.True(edit.Succeeded, edit.Error);
        var definition = Parse(edit.Yaml!);
        Assert.Equal("true", definition.Variables["APPLICATION_QA_ENABLED"]);
        Assert.Equal("oe-qa", definition.Variables["APPLICATION_QA_PIPELINE"]);
        Assert.Equal("oe-deploy-prod", Assert.Single(definition.OnSuccess).Pipeline);
    }

    [Theory]
    [InlineData("name: x\nextends: application-candidate@12\n", "application-candidate")]
    [InlineData("name: x\nextends: application-candidate\n", "application-candidate")]
    [InlineData("name: x\nstages: []\n", null)]
    public void TheExtendedTemplate_IsReadWithoutItsVersion(string yaml, string? expected) =>
        Assert.Equal(expected, PipelineSetupReconcileYamlEditor.ExtendedTemplate(yaml));

    [Fact]
    public void ANameThatCannotBeWrittenSafely_IsRefused()
    {
        var target = Target() with { DeployAfterSuccess = "oe\"deploy" };

        var edit = PipelineSetupReconcileYamlEditor.Apply(FirstPassCandidate, target);

        Assert.False(edit.Succeeded);
    }
}
