// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Pipelines;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Pipelines;

/// <summary>R-25 (prod, Ikaeros, Ats, Lexaidos 2026-11-22): the variables the Compose file reads with an empty default
/// (<c>${ADMIN_EMAIL:-}</c>) were listed nowhere, and « Générer » was offered for values only their owner supplies (a Web Push key
/// pair, an external API key).</summary>
public sealed class PipelineProductionOptionalValuesTests : BunitContext
{
    private const string Analysis = "api/pipelines/setup/production-analysis";
    private const string Apply = "api/pipelines/setup/production-apply";

    private readonly BunitTestHelper.TestHandler _handler;

    public PipelineProductionOptionalValuesTests() => _handler = BunitTestHelper.RegisterServices(this);

    private static PipelineProductionAnalysisDto ReadableAnalysis() => new()
    {
        Readable = true,
        Branch = "develop",
        ComposeFiles = ["deploy/compose/remote.compose.yml"],
        ComposeFile = "deploy/compose/remote.compose.yml",
        Servers = [new ProductionServerDto { Id = 1, Name = "vps" }],
        DefaultServer = "vps",
        Variables =
        [
            new() { Name = "DOMAIN", Kind = ProductionVariableKind.NeedsValue },
            new() { Name = "TURN_SECRET", Kind = ProductionVariableKind.NeedsValue, Secret = true },
            new() { Name = "WEBPUSH_PRIVATE_KEY", Kind = ProductionVariableKind.NeedsValue, Secret = true },
            new() { Name = "BITCOIN_QUANTITY_SECRET", Kind = ProductionVariableKind.NeedsValue, Secret = true },
            new() { Name = "ADMIN_EMAIL", Kind = ProductionVariableKind.Optional },
            new() { Name = "ADMIN_PASSWORD", Kind = ProductionVariableKind.Optional, Secret = true },
            new() { Name = "SMTP_HOST", Kind = ProductionVariableKind.Optional },
            new() { Name = "AI_API_KEY", Kind = ProductionVariableKind.Optional, Secret = true },
            new() { Name = "SMTP_PORT", Kind = ProductionVariableKind.Optional, DefaultValue = "587" },
            new() { Name = "JWT_KEY", Kind = ProductionVariableKind.GeneratedSecret, Secret = true }
        ]
    };

    private async Task<(IRenderedComponent<PipelineProductionPanel> Cut, PipelineSetupProduction Setup)> RenderPanelAsync()
    {
        _handler.SetJsonResponse(HttpMethod.Post, Analysis, ReadableAnalysis());
        var setup = new PipelineSetupProduction(Services.GetRequiredService<ApiClient>(), () => { });
        await setup.LoadAsync(7);
        return (Render<PipelineProductionPanel>(parameters => parameters.Add(panel => panel.Setup, setup)), setup);
    }

    [Fact]
    public async Task TheOptionalValues_AreListedApart_NeverAmongTheRequiredOnes()
    {
        var (cut, _) = await RenderPanelAsync();

        var optional = cut.Find("[data-testid='setup-production-optional']");
        string[] expected = ["ADMIN_EMAIL", "ADMIN_PASSWORD", "SMTP_HOST", "AI_API_KEY", "SMTP_PORT"];
        Assert.All(expected, name => Assert.NotNull(optional.QuerySelector($"#setup-production-value-{name}")));
        Assert.Equal(expected.Length, optional.QuerySelectorAll("[data-testid='setup-production-optional-row']").Length);
        Assert.Equal("PipelineSetupProdKindOptional", cut.Find("[data-testid='setup-production-kind-ADMIN_EMAIL']").TextContent.Trim());

        var required = cut.Find("[data-testid='setup-production-to-fill']");
        Assert.All(expected, name => Assert.Null(required.QuerySelector($"#setup-production-value-{name}")));
        // Nothing is generated for an optional value.
        Assert.All(expected, name => Assert.Empty(cut.FindAll($"[data-testid='setup-production-generate-{name}']")));
    }

    [Fact]
    public async Task Generate_IsOfferedForTheApplicationsOwnSecret_NeverForAValueItsOwnerSupplies()
    {
        var (cut, _) = await RenderPanelAsync();

        Assert.NotEmpty(cut.FindAll("[data-testid='setup-production-generate-TURN_SECRET']"));
        Assert.Empty(cut.FindAll("[data-testid='setup-production-generate-WEBPUSH_PRIVATE_KEY']"));
        Assert.Empty(cut.FindAll("[data-testid='setup-production-generate-BITCOIN_QUANTITY_SECRET']"));
    }

    [Fact]
    public async Task AnOptionalValueTyped_IsSentByTheCreation_AndOneLeftEmptyIsNot()
    {
        var (cut, setup) = await RenderPanelAsync();
        _handler.SetJsonResponse(HttpMethod.Post, Apply, new PipelineProductionApplyResultDto());

        await cut.Find("#setup-production-value-ADMIN_EMAIL").InputAsync(new ChangeEventArgs { Value = "ops@example.org" });
        await setup.ApplyAsync(7);

        Assert.Contains("\"ADMIN_EMAIL\":\"ops@example.org\"", _handler.LastRequestBody, StringComparison.Ordinal);
        Assert.DoesNotContain("SMTP_HOST", _handler.LastRequestBody, StringComparison.Ordinal);
    }
}
