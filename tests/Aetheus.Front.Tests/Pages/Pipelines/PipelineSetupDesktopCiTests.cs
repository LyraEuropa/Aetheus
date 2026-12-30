// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Pipelines;
using Aetheus.Shared.Components.Pipelines;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Aetheus.Front.Tests.Pages.Pipelines;

/// <summary>D18-24f: a desktop application (a <c>*.Linux.slnf</c> and a MAUI project) gets two CI pipelines from the wizard, since
/// one step pinned to a system places a whole run on one agent: <c>-ci</c> on a Linux agent (the core, from the solution filter) and
/// <c>-ci-windows</c> on the Windows agent (the MAUI head and the setup). Both feed the candidate. The YAML is the real builder's;
/// what a run does with it is covered by the template tests (DesktopInstallerTemplateTests, DesktopControlMsiTemplateTests).</summary>
public sealed class PipelineSetupDesktopCiTests
{
    private static readonly IDeserializer Yaml = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance).IgnoreUnmatchedProperties().Build();

    private static readonly PipelineSetupDesktopDto Desktop = new()
    {
        SolutionFilter = "App.Linux.slnf",
        Project = "src/App/App.csproj",
        Framework = "net11.0-windows10.0.19041.0",
        InstallerDefinition = "src/App/Installer/product.json",
        InstallerLicense = "src/App/Installer/License.rtf"
    };

    private static PipelineSetupYamlInput Input(PipelineSetupDesktopDto? desktop) => new(
        "app", (false, true, false), "package-web-analytics-dotnet",
        Rollback: false, Quality: true, Security: true, Qa: false, QaExtended: false, SecurityHistory: false,
        ["ci", "ci-windows", "quality", "security", "candidate"], Desktop: desktop);

    private static PipelineYamlDefinition Build(string name, string template, PipelineSetupDesktopDto? desktop) =>
        Yaml.Deserialize<PipelineYamlDefinition>(PipelineSetupYamlBuilder.Build(name, template, 1, Input(desktop)));

    private static IReadOnlyList<PipelineRole> Roles(bool desktop, bool ci = true, bool candidate = true) =>
        PipelineSetupRolePlan.For(
            new PipelineSetupRoleChoices(ci, false, false, false, false, false, candidate, false, false, false, false),
            (name, chosen) => chosen && (name is "ci" or "candidate"), sameProject: true, PipelineSetupStack.DotNet, new PipelineSetupExternalChoices(), desktop);

    [Fact]
    public void ADesktopApplication_GetsAWindowsCiBesideItsLinuxCi_BothOnTheCiTemplate()
    {
        var roles = Roles(desktop: true);

        Assert.Equal(["ci", "ci-windows", "candidate"], roles.Select(role => role.Suffix));
        Assert.Equal(["application-ci", "application-ci", "application-candidate"], roles.Select(role => role.TemplateName));
    }

    [Fact]
    public void WithoutADesktopApplication_TheCiIsOnePipeline_AsBefore()
    {
        Assert.Equal(["ci", "candidate"], Roles(desktop: false).Select(role => role.Suffix));
    }

    /// <summary>The Windows CI follows the CI: a candidate alone still needs both.</summary>
    [Fact]
    public void ACandidateAlone_StillCreatesBothCis()
    {
        Assert.Equal(["ci", "ci-windows", "candidate"], Roles(desktop: true, ci: false).Select(role => role.Suffix));
    }

    [Fact]
    public void TheLinuxCi_BuildsTheSolutionFilter_AndDefaultsItsRunsToLinux()
    {
        var ci = Build("app-ci", DeliveryTemplateNames.Ci, Desktop);

        var parameter = Assert.Single(ci.Parameters);
        Assert.Equal(("agentOs", "linux"), (parameter.Name, parameter.Default));
        Assert.Equal("App.Linux.slnf", ci.Variables["APPLICATION_SOLUTION_FILE"]);
        Assert.DoesNotContain("APPLICATION_DESKTOP_PROJECT", ci.Variables.Keys);
        Assert.DoesNotContain("APPLICATION_INSTALLER_DEFINITION", ci.Variables.Keys);
        // The control MSI needs a Linux project and a Linux oe-installer version nobody can read from the repository.
        Assert.DoesNotContain("APPLICATION_DESKTOP_CONTROL_PROJECT", ci.Variables.Keys);
    }

    /// <summary>User decision 2026-12-21: the quality re-measures the coverage from the same filter when the Linux CI sealed none,
    /// never from the whole solution, which holds the Windows-only projects.</summary>
    [Fact]
    public void TheQuality_ReadsTheSolutionFilterToo()
    {
        var quality = Build("app-quality", DeliveryTemplateNames.Quality, Desktop);

        Assert.Equal("App.Linux.slnf", quality.Variables["APPLICATION_SOLUTION_FILE"]);
        Assert.DoesNotContain("APPLICATION_DESKTOP_PROJECT", quality.Variables.Keys);
    }

    [Fact]
    public void TheWindowsCi_PublishesTheHeadAndBuildsTheSetup_AndDefaultsItsRunsToWindows()
    {
        var ci = Build("app-ci-windows", DeliveryTemplateNames.Ci, Desktop);

        var parameter = Assert.Single(ci.Parameters);
        Assert.Equal(("agentOs", "windows"), (parameter.Name, parameter.Default));
        Assert.Equal("src/App/App.csproj", ci.Variables["APPLICATION_DESKTOP_PROJECT"]);
        Assert.Equal("net11.0-windows10.0.19041.0", ci.Variables["APPLICATION_DESKTOP_FRAMEWORK"]);
        Assert.Equal("src/App/Installer/product.json", ci.Variables["APPLICATION_INSTALLER_DEFINITION"]);
        Assert.Equal("src/App/Installer/License.rtf", ci.Variables["APPLICATION_INSTALLER_LICENSE"]);
        Assert.DoesNotContain("APPLICATION_SOLUTION_FILE", ci.Variables.Keys);
    }

    [Fact]
    public void AnInstallerFileTheRepositoryDoesNotHold_IsNotDeclared()
    {
        var withoutInstaller = new PipelineSetupDesktopDto { SolutionFilter = "App.Linux.slnf", Project = "src/App/App.csproj" };

        var ci = Build("app-ci-windows", DeliveryTemplateNames.Ci, withoutInstaller);
        var security = Build("app-security", DeliveryTemplateNames.Security, withoutInstaller);

        Assert.Equal("src/App/App.csproj", ci.Variables["APPLICATION_DESKTOP_PROJECT"]);
        Assert.DoesNotContain("APPLICATION_DESKTOP_FRAMEWORK", ci.Variables.Keys);
        Assert.DoesNotContain("APPLICATION_INSTALLER_DEFINITION", ci.Variables.Keys);
        Assert.DoesNotContain("APPLICATION_INSTALLER_LICENSE", ci.Variables.Keys);
        Assert.DoesNotContain("APPLICATION_HAS_DESKTOP_INSTALLER", security.Variables.Keys);
    }

    [Fact]
    public void TheCandidateNamesBothCis_AndTheSecurityLearnsThatASetupExists()
    {
        var candidate = Build("app-candidate", DeliveryTemplateNames.Candidate, Desktop);
        var security = Build("app-security", DeliveryTemplateNames.Security, Desktop);

        Assert.Equal("app-ci", candidate.Variables["APPLICATION_CI_PIPELINE"]);
        Assert.Equal("app-ci-windows", candidate.Variables["APPLICATION_WINDOWS_CI_PIPELINE"]);
        Assert.Equal("true", security.Variables["APPLICATION_HAS_DESKTOP_INSTALLER"]);
        Assert.Empty(candidate.Parameters);
    }

    [Fact]
    public void WithoutADesktopApplication_NoPipelineIsWrittenDifferently()
    {
        var plain = new PipelineSetupYamlInput(
            "app", (false, true, false), "package-web-analytics-dotnet",
            Rollback: false, Quality: true, Security: true, Qa: false, QaExtended: false, SecurityHistory: false,
            ["ci", "quality", "security", "candidate"]);

        foreach (var (name, template) in new[] { ("app-ci", DeliveryTemplateNames.Ci), ("app-security", DeliveryTemplateNames.Security), ("app-candidate", DeliveryTemplateNames.Candidate) })
        {
            var yaml = PipelineSetupYamlBuilder.Build(name, template, 1, plain);
            Assert.DoesNotContain("APPLICATION_WINDOWS_CI_PIPELINE", yaml, StringComparison.Ordinal);
            Assert.DoesNotContain("APPLICATION_SOLUTION_FILE", yaml, StringComparison.Ordinal);
            Assert.DoesNotContain("APPLICATION_DESKTOP", yaml, StringComparison.Ordinal);
            Assert.DoesNotContain("parameters:", yaml, StringComparison.Ordinal);
        }
    }
}
