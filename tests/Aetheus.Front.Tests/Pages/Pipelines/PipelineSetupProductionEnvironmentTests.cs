// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Text.Json;
using Aetheus.Front.Components.Pipelines;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using YamlDotNet.Serialization;

namespace Aetheus.Front.Tests.Pages.Pipelines;

/// <summary>User decision 2026-12-11 (option a): the projects the wizard created had no environment, so their overview's
/// "Create an environment" step stayed to do and their deployment went through no environment. Creating the production
/// deployment now asks the backend for the project's production environment with the production server, and the deployment
/// is written to go through it (its <c>deployEnvironment</c> parameter); when none is bound, the deployment is written as
/// before and the creation goes on.</summary>
public sealed class PipelineSetupProductionEnvironmentTests : BunitContext
{
    private const string Analysis = "api/pipelines/setup/production-analysis";
    private const string Apply = "api/pipelines/setup/production-apply";
    private const string Environment = "api/pipelines/setup/production-environment";
    private const string Server = "build-host-01.example";

    private static readonly IDeserializer Yaml = new DeserializerBuilder().Build();
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly BunitTestHelper.TestHandler _handler;

    public PipelineSetupProductionEnvironmentTests() => _handler = BunitTestHelper.RegisterServices(this);

    private async Task<CreatePipelineRequest[]> CreateAsync()
    {
        _handler.SetPaginatedJsonResponse("api/projects", [new ProjectDto { Id = 7, Name = "Atlas", DefaultBranch = "develop" }]);
        _handler.SetJsonResponse("api/pipelines/templates", TemplateCatalog());
        _handler.SetJsonResponse(HttpMethod.Post, "api/pipelines", new PipelineDto { Id = 91 });
        _handler.SetJsonResponse(HttpMethod.Post, "api/pipelines/setup/readiness",
            new PipelineSetupReadinessDto { RepositoryInspected = true, InspectedBranch = "develop" });
        _handler.SetJsonResponse(HttpMethod.Post, Analysis, new PipelineProductionAnalysisDto
        {
            Readable = true,
            Branch = "develop",
            ComposeFiles = ["deploy/compose/remote.compose.yml"],
            ComposeFile = "deploy/compose/remote.compose.yml",
            Servers = [new ProductionServerDto { Id = 5, Name = Server }],
            DefaultServer = Server,
            Variables = [new() { Name = "PORT_FRONT", Kind = ProductionVariableKind.Port }]
        });
        _handler.SetJsonResponse(HttpMethod.Post, Apply, new PipelineProductionApplyResultDto
        {
            ComposeFile = "deploy/compose/remote.compose.yml",
            Server = Server,
            Strategy = "replace",
            DeclaresApi = true,
            ConfigRepository = new ProjectConfigRepositoryDto { Id = 9, Name = "Atlas configuration", Slug = "atlas-config" }
        });
        Services.GetRequiredService<NavigationManager>().NavigateTo("http://localhost/pipelines/setup?projectId=7");
        var cut = Render<PipelineSetupWizard>();
        cut.WaitForAssertion(() => Assert.Contains("Atlas", cut.Markup, StringComparison.Ordinal));
        var wizard = cut.FindComponent<WizardDialog>();
        await cut.InvokeAsync(wizard.Instance.NextStep);
        await PipelineSetupWizardTests.ChooseArchitectureAsync(cut, "application", sameProject: false);
        await cut.InvokeAsync(wizard.Instance.NextStep);
        await cut.InvokeAsync(wizard.Instance.NextStep);
        cut.WaitForAssertion(() => Assert.Contains("setup-summary", cut.Markup, StringComparison.Ordinal));
        cut.WaitForAssertion(() => Assert.False(cut.Find(".lyra-wizard__actions button.lyra-wizard__finish").HasAttribute("disabled")));
        await cut.Find(".lyra-wizard__actions button.lyra-wizard__finish").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.Equal(7, Created().Length));
        return Created();
    }

    private static List<PipelineTemplateSummaryDto> TemplateCatalog() =>
    [
        .. new[]
        {
            "application-ci", "application-quality", "application-security", "application-qa",
            "application-candidate", "application-nightly", "application-deploy-prod", "application-deploy-prod-front-back"
        }.Select(name => new PipelineTemplateSummaryDto { Id = name.GetHashCode(StringComparison.Ordinal), Name = name, Version = 1 })
    ];

    private CreatePipelineRequest[] Created() => _handler.RequestDetails
        .Where(request => request.Method == HttpMethod.Post.Method
            && request.Url.EndsWith("api/pipelines", StringComparison.OrdinalIgnoreCase))
        .Select(request => JsonSerializer.Deserialize<CreatePipelineRequest>(request.Body!, Web)!)
        .ToArray();

    /// <summary>The <c>deployEnvironment</c> the deployment pipeline is written with; null when it declares none.</summary>
    private static string? DeployEnvironment(CreatePipelineRequest[] created)
    {
        var deploy = Yaml.Deserialize<Dictionary<object, object>>(
            Assert.Single(created, pipeline => pipeline.Name == "atlas-deploy-prod").YamlDefinition);
        if (!deploy.TryGetValue("parameters", out var parameters)) return null;
        var declared = Assert.IsType<List<object>>(parameters).Cast<Dictionary<object, object>>()
            .SingleOrDefault(parameter => (string)parameter["name"] == "deployEnvironment");
        return declared?["default"] as string;
    }

    [Fact]
    public async Task CreatingTheDeployment_GivesTheProjectItsProdEnvironment_AndTheDeploymentGoesThroughIt()
    {
        _handler.SetJsonResponse(HttpMethod.Post, Environment,
            new PipelineSetupEnvironmentResultDto { Name = "prod", Outcome = PipelineSetupEnvironmentOutcome.Created });

        var created = await CreateAsync();

        var request = JsonSerializer.Deserialize<PipelineSetupEnvironmentRequest>(
            _handler.RequestDetails.Single(item => item.Url.EndsWith(Environment, StringComparison.OrdinalIgnoreCase)).Body!, Web)!;
        Assert.Equal(7, request.ProjectId);
        Assert.Equal(Server, request.Server);
        Assert.Equal("prod", DeployEnvironment(created));
        // The environment is the deployment's alone: no other pipeline is bound to it, and no host name is written.
        Assert.All(created.Where(pipeline => pipeline.Name != "atlas-deploy-prod"),
            pipeline => Assert.DoesNotContain("deployEnvironment", pipeline.YamlDefinition, StringComparison.Ordinal));
        Assert.DoesNotContain(Server, Assert.Single(created, pipeline => pipeline.Name == "atlas-deploy-prod").YamlDefinition,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task AProductionEnvironmentWithoutTheServer_IsNotBound_AndTheDeploymentRunsOnTheServerAsBefore()
    {
        _handler.SetJsonResponse(HttpMethod.Post, Environment,
            new PipelineSetupEnvironmentResultDto { Name = "prod", Outcome = PipelineSetupEnvironmentOutcome.NotBound });

        var created = await CreateAsync();

        Assert.Null(DeployEnvironment(created));
    }

    [Fact]
    public async Task ARefusedEnvironment_NeverBlocksTheCreation_AndBindsNothing()
    {
        _handler.SetResponse(HttpMethod.Post, Environment, HttpStatusCode.Forbidden);

        var created = await CreateAsync();

        Assert.Null(DeployEnvironment(created));
    }
}
