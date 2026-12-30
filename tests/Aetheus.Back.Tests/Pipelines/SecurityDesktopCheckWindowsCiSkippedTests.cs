// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// User decision 2026-12-21: when the candidate's Windows CI was skipped for lack of a Windows agent
/// (application-candidate@10 hands down APPLICATION_WINDOWS_CI_SKIPPED=true), the security of a desktop application skips its
/// desktop .NET runtime check, whose first stage restores the Windows CI payload that does not exist, and caps its grade at B
/// with the reason (cap-analysis-grade, CapAnalysisGradeFunctionTests), instead of failing. The template is resolved by the
/// real resolver and its variables expanded as at launch, the handed-down variable written over the declared one as
/// <c>PipelineVariableResolver</c> writes a trigger step's variables.
/// </summary>
public sealed class SecurityDesktopCheckWindowsCiSkippedTests
{
    private static readonly string[] DesktopStages =
    [
        "Restore desktop runtime manifests", "Check desktop .NET runtime", "Publish desktop .NET runtime findings",
        "Remove desktop analysis material"
    ];

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public async Task AWindowsCiThatRan_KeepsTheDesktopCheck_AndNothingIsCapped(string? handedDown)
    {
        var (stages, variables) = await ResolveAsync(desktop: true, handedDown);

        Assert.All(DesktopStages, name => Assert.True(Met(stages, name, variables), name));
        Assert.False(Met(stages, "Cap security grade", variables));
    }

    [Fact]
    public async Task AWindowsCiSkipped_SkipsTheDesktopCheck_AndCapsTheGradeAtB_WithTheReason()
    {
        var (stages, variables) = await ResolveAsync(desktop: true, "true");

        Assert.All(DesktopStages, name => Assert.False(Met(stages, name, variables), name));
        var cap = Assert.Single(stages, stage => stage.Name == "Cap security grade");
        Assert.True(ShippedTemplateResolution.Met(cap.Condition, variables));
        Assert.Equal(["Grade security"], cap.DependsOn);
        var step = Assert.Single(cap.Steps);
        Assert.Equal("cap-analysis-grade", step.Function);
        Assert.Equal("ANALYSIS_SECURITY_GRADE", step.With["variable"]);
        Assert.Equal("B", step.With["cap"]);
        Assert.Equal("desktop-runtime-check-not-done", step.With["reason"]);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    public async Task WithoutADesktopSetup_NeitherTheCheckNorTheCapRuns(string handedDown)
    {
        var (stages, variables) = await ResolveAsync(desktop: false, handedDown);

        Assert.All(DesktopStages, name => Assert.False(Met(stages, name, variables), name));
        Assert.False(Met(stages, "Cap security grade", variables));
    }

    private static bool Met(List<PipelineStageDefinition> stages, string name, Dictionary<string, string> variables) =>
        ShippedTemplateResolution.Met(Assert.Single(stages, stage => stage.Name == name).Condition, variables);

    private static async Task<(List<PipelineStageDefinition> Stages, Dictionary<string, string> Variables)> ResolveAsync(
        bool desktop, string? handedDown)
    {
        var pipeline = $"""
            name: demo-security
            extends: application-security@1
            trigger: manual
            variables:
              APPLICATION_CI_PIPELINE: "demo-ci"
              APPLICATION_WINDOWS_CI_PIPELINE: "demo-ci-windows"
            {(desktop ? "  APPLICATION_HAS_DESKTOP_INSTALLER: \"true\"" : string.Empty)}
            stages: []
            """;
        var definition = await ShippedTemplateResolution.ResolveAsync(
            "application-security", "generic/application-security.yaml", pipeline, []);
        var variables = new Dictionary<string, string>(definition.Variables, StringComparer.OrdinalIgnoreCase);
        if (handedDown is not null) variables["APPLICATION_WINDOWS_CI_SKIPPED"] = handedDown;
        PipelineVariableExpansion.ExpandResolved(variables, new HashSet<string>(), new HashSet<string>());
        return (YamlParsingHelper.FlattenJobs(definition), variables);
    }
}
