// SPDX-License-Identifier: EUPL-1.2
using System.Xml.Linq;

namespace Aetheus.Front.Tests.Architecture;

/// <summary>
/// R-25 item 6: the wizard's help for the <c>&lt;slug&gt;.share</c> library said "APP_SUBDOMAIN (app)" while the wizard
/// creates the entry empty (R-74, <c>PipelineRequirementKeys</c>), so the application answers on the bare domain. The text
/// is read against the value the back really writes, in both languages.
/// </summary>
public sealed class PipelineSetupShareLibraryTextTests
{
    private const string EmptySubdomainDeclaration = "new(\"APP_SUBDOMAIN\", RequirementKeyFill.Literal, string.Empty)";

    [Theory]
    [InlineData("AppStrings.resx", "APP_SUBDOMAIN, empty", "the domain itself")]
    [InlineData("AppStrings.fr-FR.resx", "APP_SUBDOMAIN, vide", "le domaine lui-même")]
    public void TheShareLibraryHelp_SaysTheApplicationSubdomainIsCreatedEmpty(string file, string emptyKey, string bareDomain)
    {
        var keys = File.ReadAllText(Path.Combine(
            RepositoryScan.Root, "src", "Aetheus.Back", "Components", "Pipelines", "PipelineRequirementKeys.cs"));
        Assert.Contains(EmptySubdomainDeclaration, keys, StringComparison.Ordinal);

        var help = XDocument.Load(Path.Combine(RepositoryScan.Root, "src", "Aetheus.Front", "Resources", file))
            .Root!.Elements("data")
            .Single(data => (string?)data.Attribute("name") == "PipelineSetupPurposeLibraryShare")
            .Element("value")!.Value;

        Assert.DoesNotContain("APP_SUBDOMAIN (app)", help, StringComparison.Ordinal);
        Assert.Contains(emptyKey, help, StringComparison.Ordinal);
        Assert.Contains(bareDomain, help, StringComparison.Ordinal);
    }
}
