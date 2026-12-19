// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Aetheus.Shared.Components.Pipelines;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>User decision 2026-12-11 (option a): the production deployment the setup wizard creates goes through the project's
/// production environment, as the platform's own does. The shipped deployment templates, resolved by the real
/// <see cref="PipelineTemplateResolver"/> as a launch resolves them, bind every stage that works on the host to the environment the
/// pipeline names in <c>deployEnvironment</c>; a pipeline that names none (every one created before) resolves as before, on
/// <c>deployServer</c> alone, and a launch without a server still names the server as the field to fill.</summary>
public sealed class GenericDeployEnvironmentBindingTests
{
    private const int OrganizationId = 7;
    private const string Server = "build-host-01.example";

    /// <summary>The deployment the wizard writes for a project whose production environment is <c>prod</c>.</summary>
    private static string WizardPipeline(string template) => $$"""
        name: demo-deploy-prod
        extends: {{template}}@1
        trigger: manual
        parameters:
          - name: deployEnvironment
            display_name: Production environment
            type: string
            required: false
            default: "prod"
            advanced: true
        variables:
          APPLICATION_PREFIX: "demo"
        stages: []
        """;

    /// <summary>A deployment created before the environment existed (Astranya, Ats, Themis...): no such parameter.</summary>
    private static string PipelineWithoutEnvironment(string template) => $"""
        name: demo-deploy-prod
        extends: {template}@1
        trigger: manual
        variables:
          APPLICATION_PREFIX: "demo"
        stages: []
        """;

    [Theory]
    [InlineData("application-deploy-prod")]
    [InlineData("application-deploy-prod-front-back")]
    public async Task TheWizardsDeployment_RunsEveryHostStageThroughTheProdEnvironment(string template)
    {
        var definition = await ResolveAsync(template, WizardPipeline(template), new() { ["candidateVersion"] = "1.0.0", ["deployServer"] = Server });

        var hostStages = HostStages(definition);
        Assert.NotEmpty(hostStages);
        Assert.All(hostStages, stage => Assert.Equal("prod", stage.Environment));
        // An environment selector wins over the agent: the dispatcher reads the environment's servers.
        Assert.All(hostStages, stage => Assert.Equal(PreflightTargetKind.Environment, PipelineRunHelpers.DescribeTarget(stage).Kind));
    }

    [Theory]
    [InlineData("application-deploy-prod")]
    [InlineData("application-deploy-prod-front-back")]
    public async Task ADeploymentThatNamesNoEnvironment_RunsOnTheServerAlone_AsBefore(string template)
    {
        var definition = await ResolveAsync(template, PipelineWithoutEnvironment(template), new() { ["candidateVersion"] = "1.0.0", ["deployServer"] = Server });

        var hostStages = HostStages(definition);
        Assert.NotEmpty(hostStages);
        Assert.All(hostStages, stage => Assert.True(string.IsNullOrEmpty(stage.Environment), $"Stage '{stage.Name}' names '{stage.Environment}'."));
        Assert.All(hostStages, stage => Assert.Equal(Server, stage.Agent));
    }

    [Fact]
    public async Task ALaunchWithoutServer_StillNamesTheServerAsTheFieldToFill_NotTheOptionalEnvironment()
    {
        const string template = "application-deploy-prod";
        var declared = await ResolveAsync(template, PipelineWithoutEnvironment(template), parameters: null);

        var empty = PipelineStageTargetParameters.FindEmptyTargets(
            declared, new Dictionary<string, string>(), new Dictionary<string, string> { ["candidateVersion"] = "1.0.0" });

        Assert.NotEmpty(empty);
        Assert.All(empty, item => Assert.Equal("deployServer", item.Parameter.Name));
    }

    private static List<PipelineStageDefinition> HostStages(PipelineYamlDefinition definition) =>
    [
        .. YamlParsingHelper.FlattenJobs(definition)
            .Where(stage => string.Equals(stage.ExecutionRole, "deploy", StringComparison.Ordinal) && !string.IsNullOrEmpty(stage.Agent))
    ];

    private static async Task<PipelineYamlDefinition> ResolveAsync(
        string template, string pipeline, Dictionary<string, string>? parameters)
    {
        var resolver = new PipelineTemplateResolver(Repository());
        return (await resolver.ResolveAsync(pipeline, OrganizationId, parameters, TestContext.Current.CancellationToken)).Definition;
    }

    /// <summary>The shipped generic templates, each at its version 1 (the catalog's one file).</summary>
    private static IPipelineTemplateRepository Repository()
    {
        var repository = Substitute.For<IPipelineTemplateRepository>();
        var id = 60;
        foreach (var (name, definition) in DeliveryTemplateCatalog.Definitions.Where(entry => DeliveryTemplateCatalog.IsGeneric(entry.Value.Resources)))
        {
            var template = new PipelineTemplate
            {
                Id = ++id,
                Name = name,
                OrganizationId = OrganizationId,
                LatestVersion = 1,
                Versions = [new PipelineTemplateVersion { Version = 1, YamlContent = DeliveryTemplateCatalog.ReadResource(definition.Resources.Single()) }]
            };
            repository.FindTemplateByNameAsync(name, OrganizationId, Arg.Any<CancellationToken>()).Returns(template);
        }
        return repository;
    }
}
