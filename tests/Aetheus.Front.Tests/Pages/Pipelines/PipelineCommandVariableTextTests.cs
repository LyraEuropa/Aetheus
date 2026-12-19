// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Front.Components.Pipelines;
using Aetheus.Front.Tests.Pages.Servers;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;

namespace Aetheus.Front.Tests.Pages.Pipelines;

/// <summary>R-25 item 3 (prod, 2026-11-22): the setup summary showed APPLICATION_DEPLOY_PROD_COMMANDS and
/// APPLICATION_CI_COMMANDS raw. They are said in words; the raw name stays only in a tooltip.</summary>
public sealed class PipelineCommandVariableTextTests : BunitContext
{
    public PipelineCommandVariableTextTests() => BunitTestHelper.RegisterServices(this);

    [Fact]
    public void TheNoDockerFinding_ShowsTheCommandsInWords_AndTheNameOnlyInItsTooltip()
    {
        var cut = Render<PipelineReadinessChecks>(parameters => parameters
            .Add(component => component.ProjectId, 4)
            .Add(component => component.ReturnUrl, "/projects/4/pipelines")
            .Add(component => component.Checks, new[]
            {
                new PipelineSetupReadinessCheckDto
                {
                    Kind = PipelineSetupReadinessKind.NoDockerRunner,
                    Severity = PipelineSetupReadinessSeverity.Warning,
                    Items = ["APPLICATION_DEPLOY_PROD_COMMANDS"]
                }
            }));

        Assert.DoesNotContain(cut.FindAll("code"), code => code.TextContent.Contains("APPLICATION_", StringComparison.Ordinal));
        Assert.Equal(
            "PipelineCommandVariable_APPLICATION_DEPLOY_PROD_COMMANDS",
            cut.Find("[data-testid='setup-readiness-item-label']").TextContent);
    }

    [Fact]
    public void TheWizardWarnings_NameNoCommandVariable_InFrench()
    {
        var previous = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo("fr-FR");
        try
        {
            var warnings = PipelineSetupDetectionText.Warnings(
                MailOperationDialogValidationTests.RealLocalizer(),
                new PipelineSetupDetectionDto { HasDotNetSolution = false, HasDockerRunner = false },
                "main",
                ["application-ci", "application-quality", PipelineSetupRoles.DeployProdTemplate]);

            Assert.NotEmpty(warnings);
            Assert.All(warnings, warning => Assert.DoesNotContain("APPLICATION_", warning, StringComparison.Ordinal));
            Assert.Contains(warnings, warning => warning.Contains("les commandes de l'intégration continue", StringComparison.Ordinal));
            Assert.Contains(warnings, warning => warning.Contains("les commandes du déploiement en production", StringComparison.Ordinal));
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = previous;
        }
    }
}
