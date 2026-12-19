// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Servers.AgentWizard;
using Bunit;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>
/// O-39: the dev-only Windows TLS bypass no longer wraps Add-Type in an empty PowerShell catch. It defines the
/// TlsFix type only when the session does not know it yet, so a second run of the command works and any other
/// Add-Type failure shows instead of being swallowed.
/// </summary>
public sealed class WizardInstallInstructionsTlsBypassTests : BunitContext
{
    public WizardInstallInstructionsTlsBypassTests() => BunitTestHelper.RegisterServices(this);

    private IRenderedComponent<WizardInstallInstructions> RenderWindows(bool devModeInsecureTls) =>
        Render<WizardInstallInstructions>(parameters => parameters
            .Add(p => p.Platform, "windows")
            .Add(p => p.ServerBaseUrl, "https://localhost:5001")
            .Add(p => p.DevModeInsecureTls, devModeInsecureTls));

    [Fact]
    public void DevMode_DefinesTheTlsFixTypeOnlyWhenMissing_WithoutAnEmptyCatch()
    {
        var markup = RenderWindows(devModeInsecureTls: true).Markup;

        Assert.Contains("-as [type])) { Add-Type", markup, StringComparison.Ordinal);
        Assert.Contains("[TlsFix]::Run()", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("catch", markup, StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionMode_EmitsNoTlsBypassAtAll()
    {
        var markup = RenderWindows(devModeInsecureTls: false).Markup;

        Assert.DoesNotContain("TlsFix", markup, StringComparison.Ordinal);
    }
}
