// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Pipelines;
using Aetheus.Shared.Components.Pipelines;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Aetheus.Front.Tests.Pages.Pipelines;

/// <summary>O-16 (ADR-064, "Pipelines sur les deux agents"): the wizard places on a Windows agent only the pipelines whose
/// template runs there (the CI), by declaring the template's <c>agentOs</c> parameter again with <c>windows</c> as default;
/// a Linux pipeline is written exactly as before.</summary>
public sealed class PipelineSetupAgentSystemTests
{
    private static readonly IDeserializer Yaml = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance).IgnoreUnmatchedProperties().Build();

    private static PipelineSetupYamlInput Input(string? agentOs) => new(
        "atlas", (true, true, false), "package-web-analytics-dotnet",
        Rollback: true, Quality: true, Security: true, Qa: true, QaExtended: false, SecurityHistory: false,
        ["ci", "quality", "candidate"], AgentOs: agentOs);

    [Fact]
    public void TheCiCreatedForWindows_DefaultsItsRunsToWindows()
    {
        var yaml = PipelineSetupYamlBuilder.Build("atlas-ci", DeliveryTemplateNames.Ci, 4, Input(PipelineSetupAgentSystem.Windows));

        var parameter = Assert.Single(Yaml.Deserialize<PipelineYamlDefinition>(yaml).Parameters);
        Assert.Equal(PipelineSetupAgentSystem.Parameter, parameter.Name);
        Assert.Equal("choice", parameter.Type);
        Assert.Equal(["linux", "windows"], parameter.AllowedValues);
        Assert.Equal("windows", parameter.Default);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(PipelineSetupAgentSystem.Linux)]
    public void TheCiCreatedForLinux_IsWrittenAsBefore(string? agentOs)
    {
        var yaml = PipelineSetupYamlBuilder.Build("atlas-ci", DeliveryTemplateNames.Ci, 4, Input(agentOs));

        Assert.Equal(PipelineSetupYamlBuilder.Build("atlas-ci", DeliveryTemplateNames.Ci, 4, Input(null)), yaml);
        Assert.Empty(Yaml.Deserialize<PipelineYamlDefinition>(yaml).Parameters);
    }

    /// <summary>Quality, security and the candidate keep Linux as the wizard's default, for the reasons ADR-064 lists (the
    /// quality and the candidate run on Windows only when a run asks for it).</summary>
    [Theory]
    [InlineData(DeliveryTemplateNames.Quality)]
    [InlineData(DeliveryTemplateNames.Security)]
    [InlineData(DeliveryTemplateNames.Candidate)]
    public void ATemplateThatStaysOnLinux_GetsNoWindowsDefault(string template)
    {
        var yaml = PipelineSetupYamlBuilder.Build("atlas-" + template, template, 4, Input(PipelineSetupAgentSystem.Windows));

        Assert.False(PipelineSetupAgentSystem.RunsOnWindows(template));
        Assert.Empty(Yaml.Deserialize<PipelineYamlDefinition>(yaml).Parameters);
    }
}
