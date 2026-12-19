// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Git;
using Aetheus.Back.Components.Pipelines;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>The optional marker of the environment sample (<c>#{NAME?}#</c>) in the production setup: a marked name is
/// planned like a variable that may stay empty (never asked), an unmarked one stays a required value, and the repair of
/// a refused name keeps the marker.</summary>
public sealed class ProductionOptionalPlaceholderTests
{
    [Fact]
    public void AMarkedPlaceholder_IsPlannedOptional_WhileAnUnmarkedExternalKeyStaysAskedFor()
    {
        var plans = ProductionTemplateVariables.Extend(
            [], new ProductionTemplates("ORS_API_KEY=#{ORS_API_KEY?}#\nSTRIPE_API_KEY=#{STRIPE_API_KEY}#\n", []), "ikaeros");

        Assert.Equal(ProductionVariableKind.Optional, plans.Single(plan => plan.Name == "ORS_API_KEY").Kind);
        Assert.Equal(ProductionVariableKind.NeedsValue, plans.Single(plan => plan.Name == "STRIPE_API_KEY").Kind);
    }

    [Fact]
    public void ANameMarkedOptionalInOnePlaceAndRequiredInAnother_IsPlannedAsRequired()
    {
        var plans = ProductionTemplateVariables.Extend(
            [], new ProductionTemplates("A=#{STRIPE_API_KEY?}#\nB=#{STRIPE_API_KEY}#\n", []), "ikaeros");

        Assert.Equal(ProductionVariableKind.NeedsValue, Assert.Single(plans).Kind);
    }

    [Fact]
    public void TheRepairOfARefusedName_KeepsTheOptionalMarker()
    {
        const string sample = "ENV=#{ENV?}#\nAPPNAME=#{APPNAME}#\n";

        Assert.Equal("ENV=#{DEPLOY_ENV?}#\nAPPNAME=#{APPNAME}#\n", ProductionEnvSampleRepair.Rewrite(sample));
        Assert.Equal("ENV", Assert.Single(ProductionEnvSampleRepair.Find(sample)).Name);
    }

    [Fact]
    public async Task TheLaunchChecks_AskOnlyForTheRequiredNamesOfTheSample()
    {
        var configuration = Substitute.For<IProjectConfigRepositoryService>();
        configuration.ReadAsync(2, ".pipeline/configs/env/production.env", Arg.Any<string?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns("A=#{DB_PASSWORD}#\nB=#{ORS_API_KEY?}#\n");
        var definition = new PipelineYamlDefinition
        {
            Name = "deploy",
            Stages =
            [
                new PipelineStageDefinition
                {
                    Name = "Deploy",
                    Agent = "linux-01",
                    Steps =
                    [
                        new PipelineStepDefinition
                            { Name = "Up", Shell = "$AETHEUS_ENV_FILE_B64", EnvTemplate = ".pipeline/configs/env/production.env" }
                    ]
                }
            ]
        };
        var sut = new PipelineEnvTemplateNames(configuration, Substitute.For<IGitLightService>(), NullLogger.Instance);

        var names = await sut.ReadAsync(definition, 2, TestContext.Current.CancellationToken);

        Assert.Equal(["DB_PASSWORD"], names);
    }
}
