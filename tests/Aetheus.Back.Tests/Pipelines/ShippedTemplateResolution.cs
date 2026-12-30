// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data.Entities;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// A project pipeline that extends one shipped template, resolved by the real <see cref="PipelineTemplateResolver"/>
/// against the template's embedded file, with the run parameters a launch would hand it.
/// </summary>
internal static class ShippedTemplateResolution
{
    private const int OrganizationId = 3;

    /// <summary>The pipeline <paramref name="pipelineYaml"/>, which extends <paramref name="templateName"/>@1, resolved
    /// against <paramref name="resource"/>.</summary>
    internal static async Task<PipelineYamlDefinition> ResolveAsync(
        string templateName, string resource, string pipelineYaml, Dictionary<string, string> parameters) =>
        (await ResolveWithSnapshotAsync(templateName, resource, pipelineYaml, parameters)).Definition;

    /// <summary>The same resolution with the YAML a run keeps of it (<c>PipelineRun.YamlSnapshot</c>).</summary>
    internal static async Task<(PipelineYamlDefinition Definition, string Yaml)> ResolveWithSnapshotAsync(
        string templateName, string resource, string pipelineYaml, Dictionary<string, string> parameters)
    {
        var repository = Substitute.For<IPipelineTemplateRepository>();
        repository.FindTemplateByNameAsync(templateName, OrganizationId, Arg.Any<CancellationToken>()).Returns(new PipelineTemplate
        {
            Id = 41,
            Name = templateName,
            OrganizationId = OrganizationId,
            LatestVersion = 1,
            Versions = [new PipelineTemplateVersion { Version = 1, YamlContent = DeliveryTemplateCatalog.ReadResource(resource) }]
        });
        var resolution = await new PipelineTemplateResolver(repository)
            .ResolveAsync(pipelineYaml, OrganizationId, parameters, TestContext.Current.CancellationToken);
        return (resolution.Definition, resolution.Yaml);
    }

    /// <summary>Whether <paramref name="condition"/> is met, evaluated as the dispatcher does after a success.</summary>
    internal static bool Met(string? condition, IReadOnlyDictionary<string, string> variables) =>
        PipelineConditionEvaluator.Evaluate(condition, variables, previousStageFailed: false).Met;
}
