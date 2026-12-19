// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Vaults;
using Bunit;

namespace Aetheus.Front.Tests.Pages;

/// <summary>R-23 / ADR-063: the dialog that shows the public half of a generated signing key warns when the vault belongs to a
/// project, an environment or a server: the scripts of that scope's pipelines can read the private key it now holds.</summary>
public class AgentSigningKeyDialogTests : BunitContext
{
    private static readonly AgentSigningKeyDto Key = new() { PublicEntryJson = "{\"label\":\"k\",\"publicKey\":\"x\"}", KeyId = new string('a', 32) };

    public AgentSigningKeyDialogTests()
    {
        BunitTestHelper.RegisterServices(this);
    }

    [Fact]
    public void OwnedVault_ShowsTheWarning_NamingTheOwnerAndTheDedicatedVault()
    {
        var cut = Render<AgentSigningKeyDialog>(p => p.Add(x => x.Key, Key).Add(x => x.OwnerName, "Aetheus"));

        var warning = cut.Find("#agent-signing-owner-warning");
        Assert.Contains("AgentSigningKeyOwnedWarning", warning.TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void GlobalVault_ShowsNoWarning()
    {
        var cut = Render<AgentSigningKeyDialog>(p => p.Add(x => x.Key, Key));

        Assert.Empty(cut.FindAll("#agent-signing-owner-warning"));
    }

    [Fact]
    public void OwnerLabel_IsTheNarrowestOwner_OrNullForAGlobalVault()
    {
        Assert.Null(AgentSigningKeyDialog.OwnerLabel(new VaultDetailDto()));
        Assert.Equal("P", AgentSigningKeyDialog.OwnerLabel(new VaultDetailDto { ProjectName = "P" }));
        Assert.Equal("E", AgentSigningKeyDialog.OwnerLabel(new VaultDetailDto { ProjectName = "P", EnvironmentName = "E" }));
        Assert.Equal("S", AgentSigningKeyDialog.OwnerLabel(new VaultDetailDto { ProjectName = "P", EnvironmentName = "E", ProjectServerName = "S" }));
    }
}
