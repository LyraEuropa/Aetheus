// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Front.Components.Projects;
using Aetheus.Front.Components.Servers;
using Aetheus.Shared.Components.Organizations;
using Bunit;
using LyraEuropa.Blazor.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Shared;

/// <summary>
/// ORG25-2: what a creation form sends. In production a site Admin had chosen the second organization, and neither the
/// server assistant nor the project form sent it: both landed in the first one. With every organization chosen, the form
/// asks for one and sends nothing until it is given.
/// </summary>
public sealed class CreationOrganizationTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public CreationOrganizationTests()
    {
        _handler = BunitTestHelper.RegisterServices(this, authenticated: true, isAdmin: true);
        JSInterop.Mode = JSRuntimeMode.Loose;
        _handler.SetJsonResponse("api/organizations/me", new List<MyOrganizationDto>());
        _handler.SetJsonResponse("api/organizations/administered", new List<AdministeredOrganizationDto> { new(3, "Aetheus", []), new(8, "Dacer", []) });
        _handler.SetJsonResponse(HttpMethod.Get, "api/servers/agent-server-url", new { Url = "https://localhost:5301" });
        _handler.SetJsonResponse(HttpMethod.Post, "api/projects", new ProjectDto { Id = 7, Name = "zz" });
        _handler.SetJsonResponse(HttpMethod.Post, "api/auth/registration-tokens",
            new RegistrationTokenDto { Id = 9, Token = "zz-token", ExpiresAt = DateTime.UtcNow.AddHours(24) });
    }

    private async Task ChooseAsync(int organizationId)
    {
        var orgs = Services.GetRequiredService<ActiveOrganizationService>();
        await orgs.RefreshAsync(Xunit.TestContext.Current.CancellationToken);
        await orgs.SetActiveAsync(organizationId);
    }

    private List<string?> Bodies(string url) =>
        [.. _handler.RequestDetails.Where(request => request.Method == "POST" && request.Url.EndsWith(url, StringComparison.Ordinal)).Select(request => request.Body)];

    private static int? OrganizationOf(string? body) =>
        JsonDocument.Parse(body!).RootElement.EnumerateObject()
            .FirstOrDefault(property => property.NameEquals("organizationId") || property.NameEquals("OrganizationId")) is { Value.ValueKind: JsonValueKind.Number } found
            ? found.Value.GetInt32()
            : null;

    private static Task PickAsync(IRenderedComponent<Microsoft.AspNetCore.Components.IComponent> cut, int organizationId) =>
        cut.InvokeAsync(() => cut.FindComponent<CreationOrganizationField>().FindComponent<LyraDropDown<int?>>()
            .Instance.ValueChanged.InvokeAsync(organizationId));

    [Fact]
    public async Task ProjectForm_WithAnOrganizationChosen_NamesItAndSendsIt()
    {
        await ChooseAsync(8);
        var cut = Render<ProjectFormDialog>();
        Assert.Equal("Dacer", cut.FindComponent<CreationOrganizationField>().Find("input").GetAttribute("value"));

        cut.Find("input#project-form-name").Input("zz-dacer");
        await cut.Find("form").SubmitAsync();

        Assert.Equal(8, OrganizationOf(Assert.Single(Bodies("api/projects"))));
    }

    [Fact]
    public async Task ProjectForm_WithEveryOrganization_AsksForOne_AndSendsNothingUntilThen()
    {
        await ChooseAsync(ActiveOrganizationService.AllOrganizationsId);
        var cut = Render<ProjectFormDialog>();
        cut.Find("input#project-form-name").Input("zz-dacer");

        await cut.Find("form").SubmitAsync();
        Assert.Empty(Bodies("api/projects"));
        Assert.Contains("CreationOrganizationRequired", cut.Markup, StringComparison.Ordinal);

        await PickAsync(cut, 8);
        await cut.Find("form").SubmitAsync();
        Assert.Equal(8, OrganizationOf(Assert.Single(Bodies("api/projects"))));
    }

    [Fact]
    public async Task ServerAssistant_WithAnOrganizationChosen_AsksForATokenOfIt()
    {
        await ChooseAsync(8);
        var cut = Render<AddAgent>();

        await AdvanceToInstallAsync(cut);

        await cut.WaitForAssertionAsync(() => Assert.Equal(8, OrganizationOf(Assert.Single(Bodies("api/auth/registration-tokens")))));
    }

    [Fact]
    public async Task ServerAssistant_WithEveryOrganization_StaysOnTheFirstStepUntilOneIsPicked()
    {
        await ChooseAsync(ActiveOrganizationService.AllOrganizationsId);
        var cut = Render<AddAgent>();
        Assert.True(cut.Find("button.lyra-wizard__next").HasAttribute("disabled"));

        await PickAsync(cut, 8);
        Assert.False(cut.Find("button.lyra-wizard__next").HasAttribute("disabled"));
        await AdvanceToInstallAsync(cut);

        await cut.WaitForAssertionAsync(() => Assert.Equal(8, OrganizationOf(Assert.Single(Bodies("api/auth/registration-tokens")))));
    }

    private static async Task AdvanceToInstallAsync(IRenderedComponent<AddAgent> cut)
    {
        await cut.Find("button.lyra-wizard__next").ClickAsync(new());
        await cut.Find("button.lyra-wizard__next").ClickAsync(new());
    }

    // INST-27: a token already used, expired or made for another organization never comes back on the install step.

    /// <summary>Each POST makes a token of its own (zz-token-1, zz-token-2...); <paramref name="states"/> says how the server
    /// reads each one afterwards.</summary>
    private void MakeNumberedTokens(params RegistrationTokenDto[] states)
    {
        var made = 0;
        _handler.SetAsyncJsonResponse(HttpMethod.Post, "api/auth/registration-tokens", _ =>
        {
            made++;
            return Task.FromResult(new RegistrationTokenDto { Id = made, Token = $"zz-token-{made}" });
        });
        for (var index = 0; index < states.Length; index++)
            _handler.SetJsonResponse(HttpMethod.Get, $"api/auth/registration-tokens/{index + 1}", states[index] with { Id = index + 1 });
    }

    private static string? ShownToken(IRenderedComponent<AddAgent> cut) =>
        cut.FindComponents<Aetheus.Front.Components.Servers.AgentWizard.WizardInstallStep>() is [var step] ? step.Instance.InstallerToken : null;

    [Theory]
    [InlineData(false, false, "zz-token-1", 1)]
    [InlineData(true, false, "zz-token-2", 2)]
    [InlineData(false, true, "zz-token-2", 2)]
    public async Task ServerAssistant_ComingBackToTheInstallStep_ShowsATokenThatStillServes(bool used, bool expired, string shown, int made)
    {
        await ChooseAsync(8);
        MakeNumberedTokens(new RegistrationTokenDto(), new RegistrationTokenDto());
        var cut = Render<AddAgent>();
        await AdvanceToInstallAsync(cut);
        await cut.WaitForAssertionAsync(() => Assert.Equal("zz-token-1", ShownToken(cut)));
        await cut.Find("button.lyra-wizard__previous").ClickAsync(new());

        _handler.SetJsonResponse(HttpMethod.Get, "api/auth/registration-tokens/1", new RegistrationTokenDto { Id = 1, IsUsed = used, IsExpired = expired });
        await cut.Find("button.lyra-wizard__next").ClickAsync(new());

        await cut.WaitForAssertionAsync(() => Assert.Equal(shown, ShownToken(cut)));
        Assert.Equal(made, Bodies("api/auth/registration-tokens").Count);
        await cut.Instance.DisposeAsync();
    }

    [Fact]
    public async Task ServerAssistant_WhenTheShownTokenIsUsed_LeavesTheInstallStepForTheServerFound()
    {
        await ChooseAsync(8);
        MakeNumberedTokens(new RegistrationTokenDto { IsUsed = true, UsedByServerId = 7 });
        _handler.SetJsonResponse("api/servers/7", new ServerDetailDto { Id = 7, Name = "edge-vps-01" });
        var cut = Render<AddAgent>();

        await AdvanceToInstallAsync(cut);

        await cut.WaitForAssertionAsync(() => Assert.Contains("WizardAgentDetected", cut.Markup, StringComparison.Ordinal));
        Assert.Null(ShownToken(cut));
        await cut.Instance.DisposeAsync();
    }

    [Fact]
    public async Task ServerAssistant_WhenTheShownTokenExpires_ReplacesItOnTheSpot()
    {
        await ChooseAsync(8);
        MakeNumberedTokens(new RegistrationTokenDto { IsExpired = true }, new RegistrationTokenDto());
        var cut = Render<AddAgent>();

        await AdvanceToInstallAsync(cut);

        await cut.WaitForAssertionAsync(() => Assert.Equal("zz-token-2", ShownToken(cut)));
        await cut.Instance.DisposeAsync();
    }

    [Fact]
    public async Task ServerAssistant_WhenAnotherOrganizationIsPicked_MakesATokenOfIt()
    {
        await ChooseAsync(ActiveOrganizationService.AllOrganizationsId);
        MakeNumberedTokens(new RegistrationTokenDto(), new RegistrationTokenDto());
        var cut = Render<AddAgent>();
        await PickAsync(cut, 8);
        await AdvanceToInstallAsync(cut);
        await cut.WaitForAssertionAsync(() => Assert.Equal("zz-token-1", ShownToken(cut)));
        await cut.Find("button.lyra-wizard__previous").ClickAsync(new());
        await cut.Find("button.lyra-wizard__previous").ClickAsync(new());

        await PickAsync(cut, 3);
        await AdvanceToInstallAsync(cut);

        await cut.WaitForAssertionAsync(() => Assert.Equal("zz-token-2", ShownToken(cut)));
        Assert.Equal([8, 3], Bodies("api/auth/registration-tokens").Select(OrganizationOf));
        await cut.Instance.DisposeAsync();
    }

    [Fact]
    public async Task ServerAssistant_WhenTheOrganizationChangesWhileTheTokenIsMade_DropsThatToken()
    {
        await ChooseAsync(ActiveOrganizationService.AllOrganizationsId);
        MakeNumberedTokens(new RegistrationTokenDto(), new RegistrationTokenDto());
        var first = new TaskCompletionSource<RegistrationTokenDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var made = 0;
        _handler.SetAsyncJsonResponse(HttpMethod.Post, "api/auth/registration-tokens",
            _ => ++made == 1 ? first.Task : Task.FromResult(new RegistrationTokenDto { Id = 2, Token = "zz-token-2" }));
        var cut = Render<AddAgent>();
        await PickAsync(cut, 8);
        var advancing = AdvanceToInstallAsync(cut);
        await _handler.WhenRequestedAsync(request => request.Method == "POST" && request.Url.EndsWith("registration-tokens", StringComparison.Ordinal), 1, "the first token");
        await cut.Find("button.lyra-wizard__previous").ClickAsync(new());
        await cut.Find("button.lyra-wizard__previous").ClickAsync(new());
        await PickAsync(cut, 3);
        var again = AdvanceToInstallAsync(cut);

        first.SetResult(new RegistrationTokenDto { Id = 1, Token = "zz-token-1" });
        await Task.WhenAll(advancing, again);

        await cut.WaitForAssertionAsync(() => Assert.Equal("zz-token-2", ShownToken(cut)));
        Assert.Equal([8, 3], Bodies("api/auth/registration-tokens").Select(OrganizationOf));
        await cut.Instance.DisposeAsync();
    }

    /// <summary>A member of three organizations who may create projects in two of them, and servers in one.</summary>
    private async Task BecomeAMemberOfThreeAsync()
    {
        Services.GetRequiredService<PermissionService>().SetPermissions(
        [
            new EffectivePermissionDto { ResourceType = ResourceType.Project, Permission = Permission.Write, OrganizationId = 3 },
            new EffectivePermissionDto { ResourceType = ResourceType.Project, Permission = Permission.Admin, OrganizationId = 8 },
            new EffectivePermissionDto { ResourceType = ResourceType.Project, Permission = Permission.Read, OrganizationId = 9 },
            new EffectivePermissionDto { ResourceType = ResourceType.Project, ResourceId = 12, Permission = Permission.Write, OrganizationId = 9 },
            new EffectivePermissionDto { ResourceType = ResourceType.Server, Permission = Permission.Write, OrganizationId = 8 }
        ], isAdmin: false);
        _handler.SetJsonResponse("api/organizations/administered",
            new List<AdministeredOrganizationDto> { new(3, "Aetheus", []), new(8, "Dacer", []), new(9, "Reader", []) });
        await ChooseAsync(ActiveOrganizationService.AllOrganizationsId);
    }

    [Fact]
    public async Task OnlyTheOrganizationsWhereTheUserMayCreate_AreOffered()
    {
        await BecomeAMemberOfThreeAsync();

        var cut = Render<CreationOrganizationField>(parameters => parameters
            .Add(field => field.Id, "zz").Add(field => field.ResourceType, ResourceType.Project));

        Assert.Equal(["Aetheus", "Dacer"], cut.FindComponent<LyraDropDown<int?>>().Instance.Options!.Select(option => option.Text));
    }

    [Fact]
    public async Task TheOnlyOrganizationWhereTheUserMayCreate_IsTakenWithoutAsking()
    {
        await BecomeAMemberOfThreeAsync();
        int? taken = null;

        Render<CreationOrganizationField>(parameters => parameters
            .Add(field => field.Id, "zz").Add(field => field.ResourceType, ResourceType.Server)
            .Add(field => field.ValueChanged, (int? value) => taken = value));

        Assert.Equal(8, taken);
    }

    [Fact]
    public async Task AnOrganizationChosenWithoutTheRightToCreate_SaysSo()
    {
        await BecomeAMemberOfThreeAsync();
        await ChooseAsync(9);

        var cut = Render<CreationOrganizationField>(parameters => parameters
            .Add(field => field.Id, "zz").Add(field => field.ResourceType, ResourceType.Project));

        Assert.Contains("CreationOrganizationNoRight", cut.Markup, StringComparison.Ordinal);
    }
}
