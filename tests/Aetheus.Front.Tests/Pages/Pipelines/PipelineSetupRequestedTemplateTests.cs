// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Pipelines;

namespace Aetheus.Front.Tests.Pages.Pipelines;

/// <summary>The wizard opened for one template (<c>?templateId=</c>) ticks the option of that pipeline only. The mapping lives in
/// <see cref="PipelineSetupRequestedTemplate"/>; the wizard end to end is covered by PipelineSetupWizardTests (the nightly
/// extensions and the organization template created from one requested template).</summary>
public sealed class PipelineSetupRequestedTemplateTests
{
    [Theory]
    [InlineData("application-ci", "ci")]
    [InlineData("application-quality", "quality")]
    [InlineData("application-security", "security")]
    [InlineData("application-qa", "qa")]
    [InlineData("application-qa-extended", "qa-extended")]
    [InlineData("application-security-history", "security-history")]
    [InlineData("application-candidate", "candidate")]
    [InlineData("application-nightly", "nightly")]
    [InlineData("application-promotion", "production")]
    [InlineData("application-release-fast", "fast-deploy")]
    [InlineData("application-light", "fast-deploy")]
    [InlineData("package-telemetry", "packages")]
    [InlineData("publish-observability-packages", "packages")]
    [InlineData(PipelineSetupRequestedTemplate.ExternalSecurity, null)]
    [InlineData("not-a-template", null)]
    public void Choices_TickTheOptionOfTheRequestedTemplateOnly(string template, string? option) =>
        Assert.Equal(Only(option), PipelineSetupRequestedTemplate.Choices(template));

    [Fact]
    public void Choices_OfEveryProductionDeploymentTemplate_TickTheProductionOnly()
    {
        foreach (var template in new[] { PipelineSetupRoles.DeployProdTemplateFor(true), PipelineSetupRoles.DeployProdTemplateFor(false) })
            Assert.Equal(Only("production"), PipelineSetupRequestedTemplate.Choices(template));
    }

    /// <summary>The options with the one named ticked (none when null).</summary>
    private static PipelineSetupRoleChoices Only(string? option) => new(
        Ci: option == "ci", Quality: option == "quality", Security: option == "security", Qa: option == "qa",
        QaExtended: option == "qa-extended", SecurityHistory: option == "security-history", Candidate: option == "candidate",
        Nightly: option == "nightly", Production: option == "production", FastDeploy: option == "fast-deploy",
        Packages: option == "packages");
}
