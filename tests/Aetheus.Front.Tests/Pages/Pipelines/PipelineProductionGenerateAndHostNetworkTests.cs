// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Pipelines;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Pipelines;

/// <summary>2026-11-22: every secret to fill in offers « Générer » on the user's choice (a TURN secret used to be « À renseigner »
/// only), and a Compose service on the host network is named with the variable that chooses its mode.</summary>
public sealed class PipelineProductionGenerateAndHostNetworkTests : BunitContext
{
    private const string Analysis = "api/pipelines/setup/production-analysis";
    private const string Apply = "api/pipelines/setup/production-apply";

    private readonly BunitTestHelper.TestHandler _handler;

    public PipelineProductionGenerateAndHostNetworkTests() => _handler = BunitTestHelper.RegisterServices(this);

    private static PipelineProductionAnalysisDto ReadableAnalysis() => new()
    {
        Readable = true,
        Branch = "develop",
        ComposeFiles = ["deploy/compose/atlas.compose.yml"],
        ComposeFile = "deploy/compose/atlas.compose.yml",
        Servers = [new ProductionServerDto { Id = 1, Name = "vps" }],
        DefaultServer = "vps",
        Variables =
        [
            new() { Name = "DOMAIN", Kind = ProductionVariableKind.NeedsValue },
            new() { Name = "TURN_SECRET", Kind = ProductionVariableKind.NeedsValue, Secret = true },
            new() { Name = "TURN_NETWORK_MODE", Kind = ProductionVariableKind.Optional, DefaultValue = "host" }
        ],
        HostNetworkServices =
        [
            new() { Service = "turn", Variable = "TURN_NETWORK_MODE" },
            new() { Service = "sfu" }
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
    public async Task ASecretToFillIn_OffersGenerate_WhichFillsAStrongValueSentByTheCreation()
    {
        var (cut, setup) = await RenderPanelAsync();
        _handler.SetJsonResponse(HttpMethod.Post, Apply, new PipelineProductionApplyResultDto());

        Assert.Empty(cut.FindAll("[data-testid='setup-production-generate-DOMAIN']"));
        await cut.Find("[data-testid='setup-production-generate-TURN_SECRET']").ClickAsync(new MouseEventArgs());

        var value = setup.Values["TURN_SECRET"];
        Assert.True(value.Length >= 32, $"A generated secret of {value.Length} characters is too short.");
        Assert.Equal("PipelineSetupProdTyped", cut.Find("[data-testid='setup-production-kind-TURN_SECRET']").TextContent.Trim());
        await setup.ApplyAsync(7);
        Assert.Contains(value, _handler.LastRequestBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HostNetworkServices_AreNamed_TheInterpolatedOneWithItsVariable()
    {
        var (cut, _) = await RenderPanelAsync();

        var alert = cut.Find("[data-testid='setup-production-host-network']");
        Assert.Contains("PipelineSetupProdHostNetworkTitle", alert.TextContent, StringComparison.Ordinal);
        Assert.NotNull(alert.QuerySelector("[data-testid='setup-production-host-network-turn']"));
        Assert.NotNull(alert.QuerySelector("[data-testid='setup-production-host-network-sfu']"));
        Assert.NotNull(alert.QuerySelector("#setup-production-network-TURN_NETWORK_MODE"));
    }

    [Fact]
    public async Task TheProductionNetworkMode_TypedByTheOperator_IsSentByTheCreation()
    {
        var (cut, setup) = await RenderPanelAsync();
        _handler.SetJsonResponse(HttpMethod.Post, Apply, new PipelineProductionApplyResultDto());

        await cut.Find("#setup-production-network-TURN_NETWORK_MODE").InputAsync(new ChangeEventArgs { Value = "bridge" });
        await setup.ApplyAsync(7);

        Assert.Contains("TURN_NETWORK_MODE", _handler.LastRequestBody, StringComparison.Ordinal);
        Assert.Contains("bridge", _handler.LastRequestBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoHostNetworkService_ShowsNoWarning()
    {
        var analysis = ReadableAnalysis() with { HostNetworkServices = [] };
        _handler.SetJsonResponse(HttpMethod.Post, Analysis, analysis);
        var setup = new PipelineSetupProduction(Services.GetRequiredService<ApiClient>(), () => { });
        await setup.LoadAsync(7);

        var cut = Render<PipelineProductionPanel>(parameters => parameters.Add(panel => panel.Setup, setup));

        Assert.Empty(cut.FindAll("[data-testid='setup-production-host-network']"));
    }
}
