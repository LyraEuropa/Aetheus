// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// O-34 (user order of 2026-12-13): the generic nightly only triggers its children, so none of its stages names a system;
/// it pinned every one of them to Linux, which kept the nightly's own work off the Windows agent for no reason.
/// </summary>
public sealed class NightlyTemplateAgentSystemTests
{
    private const string ProjectPipeline = """
        name: demo-nightly
        extends: application-nightly@1
        stages: []
        """;

    [Fact]
    public async Task EveryStage_OnlyTriggersAChild_AndNamesNoSystem()
    {
        var definition = await ShippedTemplateResolution.ResolveAsync(
            "application-nightly", "generic/application-nightly.yaml", ProjectPipeline, []);
        var stages = YamlParsingHelper.FlattenJobs(definition);

        Assert.NotEmpty(stages);
        Assert.All(stages, stage => Assert.All(stage.Steps, step => Assert.Equal("trigger", step.Type)));
        Assert.All(stages, stage => Assert.Null(RunnerDemands.EffectiveOs(stage.Os, stage.Demands)));
    }
}
