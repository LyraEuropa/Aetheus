// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.PackageFeeds;
using Aetheus.Front.Components.Vaults;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Shared;

/// <summary>
/// ORG25-2 (orchestrator decision 2026-12-26): with an organization chosen, a form requires the project the new resource
/// belongs to. Creating for the whole platform is offered only to a site Admin with every organization chosen.
/// </summary>
public sealed class WholePlatformOwnerTests : BunitContext
{
    private BunitTestHelper.TestHandler _handler = default!;

    private async Task StartAsync(bool isAdmin, int? chosen)
    {
        _handler = BunitTestHelper.RegisterServices(this, authenticated: true, isAdmin: isAdmin);
        JSInterop.Mode = JSRuntimeMode.Loose;
        _handler.SetJsonResponse("api/organizations/me",
            new List<MyOrganizationDto> { new(3, "Aetheus", "aetheus", OrganizationRole.Owner), new(8, "Dacer", "dacer", OrganizationRole.Owner) });
        _handler.SetJsonResponse("api/organizations/administered", new List<AdministeredOrganizationDto> { new(3, "Aetheus", []), new(8, "Dacer", []) });
        _handler.SetPaginatedJsonResponse("api/projects", new List<ProjectDto> { new() { Id = 1, Name = "Alpha", Tags = [] } });
        var orgs = Services.GetRequiredService<ActiveOrganizationService>();
        await orgs.RefreshAsync(Xunit.TestContext.Current.CancellationToken);
        await orgs.SetActiveAsync(chosen ?? ActiveOrganizationService.AllOrganizationsId);
    }

    private static List<ProjectDto> Projects => [new ProjectDto { Id = 1, Name = "Alpha", Tags = [] }];

    [Theory]
    [InlineData(true, null, null, true)]
    [InlineData(true, 8, null, false)]
    [InlineData(false, null, null, false)]
    [InlineData(false, 8, null, false)]
    [InlineData(true, 8, false, false)]
    [InlineData(true, 8, true, true)]
    public async Task TheWholePlatform_IsOfferedAsOwner_OnlyWhereTheServerAcceptsIt(bool isAdmin, int? chosen, bool? savedOwnerless, bool offered)
    {
        await StartAsync(isAdmin, chosen);

        var cut = Render<OwnerTypeSelector>(parameters => parameters
            .Add(selector => selector.Projects, Projects)
            .Add(selector => selector.SavedOwnerless, savedOwnerless));

        Assert.Equal(offered, cut.Markup.Contains("WholePlatform", StringComparison.Ordinal));
        Assert.Equal(offered, await cut.InvokeAsync(cut.Instance.Validate));
        Assert.Equal(!offered, cut.Markup.Contains("OwnerProjectRequired", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnEnvironmentOwner_WithoutItsEnvironment_IsNotAnOwner()
    {
        await StartAsync(isAdmin: true, chosen: null);
        _handler.SetPaginatedJsonResponse("api/environments", new List<EnvironmentDto>());
        var cut = Render<OwnerTypeSelector>(parameters => parameters.Add(selector => selector.Projects, Projects));

        await cut.Find("input[value='Environment']").ChangeAsync(new() { Value = "Environment" });
        Assert.False(await cut.InvokeAsync(cut.Instance.Validate));
        Assert.Contains("OwnerProjectRequired", cut.Markup, StringComparison.Ordinal);

        await cut.InvokeAsync(() => cut.FindComponent<LyraDropDown<int?>>().Instance.ValueChanged.InvokeAsync(1));
        Assert.False(await cut.InvokeAsync(cut.Instance.Validate));
        Assert.Contains("OwnerEnvironmentRequired", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANewVault_WithAnOrganizationChosen_IsNotSentWithoutAProject()
    {
        await StartAsync(isAdmin: true, chosen: 8);
        var cut = Render<VaultEdit>();
        cut.Find("input#vault-name").Input("zz-vault");

        await cut.Find("form").SubmitAsync();

        Assert.DoesNotContain(_handler.RequestsSnapshot(), request => request.Method == "POST");
        Assert.Contains("OwnerProjectRequired", cut.Markup, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(8, false)]
    [InlineData(null, true)]
    public async Task ANewPackageFeed_WithoutAProject_IsSentOnlyWithEveryOrganizationChosen(int? chosen, bool sent)
    {
        await StartAsync(isAdmin: true, chosen);
        _handler.SetJsonResponse(HttpMethod.Post, "api/package-feeds", new PackageFeedDto { Id = 4, Name = "zz" });
        var cut = Render<PackageFeedEditDialog>();
        cut.Find("input#oe-pages-packagefeeds-packagefeededitdialog-1").Input("zz-feed");

        await cut.Find("form").SubmitAsync();

        Assert.Equal(sent, _handler.RequestsSnapshot().Any(request => request.Method == "POST"));
        Assert.Equal(!sent, cut.Markup.Contains("OwnerProjectRequired", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, 8, true)]
    [InlineData(true, null, false)]
    [InlineData(false, 8, false)]
    public async Task AnEmptyList_TellsASiteAdminWhereThePlatformsOwnElementsAre(bool isAdmin, int? chosen, bool told)
    {
        await StartAsync(isAdmin, chosen);

        var cut = Render<EmptyState>(parameters => parameters.Add(state => state.MayBelongToWholePlatform, true));

        Assert.Equal(told, cut.Markup.Contains("WholePlatformElsewhere", StringComparison.Ordinal));
        if (!told) return;
        await cut.Find("button").ClickAsync(new MouseEventArgs());
        Assert.Null(Services.GetRequiredService<ActiveOrganizationService>().Active);
    }
}
