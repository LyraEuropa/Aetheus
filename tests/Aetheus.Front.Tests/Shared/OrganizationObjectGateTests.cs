// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Shared.Components.Organizations;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Shared;

/// <summary>ORG25-1: the page of an object of another organization than the one chosen says whose it is and offers to switch.</summary>
public sealed class OrganizationObjectGateTests : BunitContext
{
    private const string Elsewhere = "[data-testid='organization-object-elsewhere']";
    private readonly BunitTestHelper.TestHandler _handler;

    public OrganizationObjectGateTests()
    {
        _handler = BunitTestHelper.RegisterServices(this, authenticated: true, isAdmin: true);
        JSInterop.Mode = JSRuntimeMode.Loose;
        _handler.SetJsonResponse("api/organizations/me", new List<MyOrganizationDto>());
        _handler.SetJsonResponse("api/organizations/administered", new List<AdministeredOrganizationDto> { new(3, "Aetheus", []), new(8, "Dacer", []) });
        _handler.SetJsonResponse("api/organizations/owner?kind=Project&id=7", new OrganizationOwnerDto(3, "Aetheus"));
        _handler.SetJsonResponse("api/organizations/owner?kind=Project&id=9", new OrganizationOwnerDto(8, "Dacer"));
    }

    private ActiveOrganizationService Orgs => Services.GetRequiredService<ActiveOrganizationService>();

    private NavigationManager Nav => Services.GetRequiredService<NavigationManager>();

    private async Task<IRenderedComponent<OrganizationObjectGate>> OpenAsync(string address, int chosen)
    {
        await Orgs.RefreshAsync(Xunit.TestContext.Current.CancellationToken);
        await Orgs.SetActiveAsync(chosen);
        Nav.NavigateTo(address);
        return Render<OrganizationObjectGate>(parameters => parameters.AddChildContent("<p id='page'>page</p>"));
    }

    private int OwnerRequests() => _handler.RequestsSnapshot().Count(request => request.Url.Contains("organizations/owner", StringComparison.Ordinal));

    [Fact]
    public async Task AnObjectOfAnotherOrganization_IsReplacedByWhoseItIs_AndSwitchingChoosesIt()
    {
        var cut = await OpenAsync("projects/7/pipelines", chosen: 8);

        cut.WaitForElement(Elsewhere);
        Assert.Empty(cut.FindAll("#page"));
        await cut.FindAll($"{Elsewhere} button")[0].ClickAsync(new());

        Assert.Equal(3, Orgs.Active!.Id);
    }

    [Fact]
    public async Task LeavingTheObject_ShowsTheNextPage()
    {
        var cut = await OpenAsync("projects/7", chosen: 8);
        cut.WaitForElement(Elsewhere);

        await cut.InvokeAsync(() => Nav.NavigateTo("projects"));

        cut.WaitForElement("#page");
        Assert.Equal(8, Orgs.Active!.Id);
    }

    [Fact]
    public async Task AnObjectOfTheOrganizationChosen_ShowsItsPage()
    {
        var cut = await OpenAsync("projects/9", chosen: 8);

        await cut.WaitForAssertionAsync(() => Assert.Equal(1, OwnerRequests()));
        Assert.NotEmpty(cut.FindAll("#page"));
        Assert.Empty(cut.FindAll(Elsewhere));
    }

    [Theory]
    [InlineData("projects/7", ActiveOrganizationService.AllOrganizationsId)]
    [InlineData("projects", 8)]
    public async Task WithEveryOrganization_OrOnAList_NothingIsAsked(string address, int chosen)
    {
        var cut = await OpenAsync(address, chosen);

        Assert.NotEmpty(cut.FindAll("#page"));
        Assert.Equal(0, OwnerRequests());
    }
}
