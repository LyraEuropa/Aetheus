// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using Aetheus.Front.Components.Servers;
using Aetheus.Shared.Components.Organizations;
using Bunit;
using LyraEuropa.Blazor.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>ORG25-3: the dialog that moves a server to another organization asks first what the move would meet, and only
/// lets it be sent with nothing in the way.</summary>
public sealed class MoveServerDialogTests : BunitContext
{
    private const string PreviewUrl = "api/servers/12/organization/move-preview?organizationId=8";
    private readonly BunitTestHelper.TestHandler _handler;

    public MoveServerDialogTests()
    {
        _handler = BunitTestHelper.RegisterServices(this, authenticated: true, isAdmin: true);
        JSInterop.Mode = JSRuntimeMode.Loose;
        _handler.SetJsonResponse("api/organizations/me", new List<MyOrganizationDto>());
        _handler.SetJsonResponse("api/organizations/administered", new List<AdministeredOrganizationDto> { new(3, "Aetheus", []), new(8, "Dacer", []) });
    }

    private Task<IRenderedComponent<MoveServerDialog>> RenderAsync(params ServerMoveBlockerDto[] blockers) => RenderAsync([], blockers);

    private async Task<IRenderedComponent<MoveServerDialog>> RenderAsync(List<string> runnerTags, ServerMoveBlockerDto[] blockers)
    {
        await Services.GetRequiredService<ActiveOrganizationService>().RefreshAsync(Xunit.TestContext.Current.CancellationToken);
        _handler.SetJsonResponse(HttpMethod.Get, PreviewUrl, new ServerMovePreviewDto
        {
            ServerId = 12,
            ServerName = "vps",
            CurrentOrganizationName = "Aetheus",
            OrganizationId = 8,
            OrganizationName = "Dacer",
            FinishedTasks = 4,
            RunnerTags = runnerTags,
            Blockers = [.. blockers]
        });
        return Render<MoveServerDialog>(parameters => parameters
            .Add(dialog => dialog.ServerId, 12).Add(dialog => dialog.ServerName, "vps").Add(dialog => dialog.OrganizationId, 3));
    }

    private static Task ChooseAsync(IRenderedComponent<MoveServerDialog> cut, int? organizationId) =>
        cut.InvokeAsync(() => cut.FindComponent<LyraDropDown<int?>>().Instance.ValueChanged.InvokeAsync(organizationId));

    private bool Moved => _handler.Requests.Any(request => request.Method == "PUT");

    [Fact]
    public async Task OffersTheOtherOrganizations_AndSendsNothingBeforeOneIsChosen()
    {
        var cut = await RenderAsync();

        Assert.Equal([8], cut.FindComponent<LyraDropDown<int?>>().Instance.Options.Select(option => option.Value!.Value));
        Assert.True(cut.Find("button.move-server-submit").HasAttribute("disabled"));
        Assert.False(cut.Instance.CanSubmit);
    }

    [Fact]
    public async Task WithNothingInTheWay_SaysWhatFollowsAndWhatStays_ThenMoves()
    {
        var cut = await RenderAsync();
        _handler.SetResponse(HttpMethod.Put, "api/servers/12/organization", HttpStatusCode.NoContent);

        await ChooseAsync(cut, 8);
        Assert.Contains("MoveServerFollows", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("MoveServerStays", cut.Markup, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll("[data-testid='move-server-tags']"));
        Assert.False(Moved);
        await cut.Find("button.move-server-submit").ClickAsync(new());

        var sent = Assert.Single(_handler.RequestDetails, request => request.Method == "PUT");
        Assert.Contains("8", sent.Body, StringComparison.Ordinal);
        Assert.Equal(LyraSeverity.Success, Assert.Single(Services.Toasts()).Severity);
    }

    [Fact]
    public async Task WithTagsPipelinesChooseItBy_SaysWhoLosesAndWhoGainsTheAgent()
    {
        var cut = await RenderAsync(["linux", "gpu"], []);

        await ChooseAsync(cut, 8);

        Assert.Contains("MoveServerTags", cut.Find("[data-testid='move-server-tags']").TextContent, StringComparison.Ordinal);
        Assert.True(cut.Instance.CanSubmit);
    }

    /// <summary>The retired server of the other organization holds a history: the dialog never advises to delete it without
    /// saying so, and first gives the way that keeps it.</summary>
    [Theory]
    [InlineData("en", "To keep its history", "are lost")]
    [InlineData("fr-FR", "Pour garder son historique", "sont perdus")]
    public void TheRetiredServerOfTheSameMachine_IsNotDeletedWithoutAWarning(string culture, string keep, string lost)
    {
        var text = Sentence("ServerMoveBlocker_SameMachineRetired", culture)!;

        Assert.Contains(keep, text, StringComparison.Ordinal);
        Assert.Contains(lost, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithSomethingInTheWay_ListsIt_OneLinePerKind_AndCannotBeSent()
    {
        var cut = await RenderAsync(
            new ServerMoveBlockerDto { Kind = ServerMoveBlockerKind.Project, Name = "Shop" },
            new ServerMoveBlockerDto { Kind = ServerMoveBlockerKind.Project, Name = "Blog" },
            new ServerMoveBlockerDto { Kind = ServerMoveBlockerKind.BackupPolicy, Name = "Nightly", ProjectName = "Shop" });

        await ChooseAsync(cut, 8);
        await cut.InvokeAsync(cut.Instance.SubmitAsync);

        Assert.Equal(2, cut.Instance.BlockerLines.Count());
        Assert.Contains("ServerMoveBlocker_Project", cut.Find("[data-testid='move-server-blockers']").TextContent, StringComparison.Ordinal);
        Assert.Contains("ServerMoveBlocker_BackupPolicy", cut.Markup, StringComparison.Ordinal);
        Assert.True(cut.Find("button.move-server-submit").HasAttribute("disabled"));
        Assert.False(Moved);
    }

    [Fact]
    public async Task ARefusedMove_SaysWhy()
    {
        var cut = await RenderAsync();
        await ChooseAsync(cut, 8);
        _handler.SetJsonResponse(HttpMethod.Put, "api/servers/12/organization",
            new ApiError { Message = "moved", Code = ServerMoveRefusalCodes.AlreadyMoved }, HttpStatusCode.Conflict);

        await cut.Find("button.move-server-submit").ClickAsync(new());

        Assert.Contains("ServerMoveAlreadyMoved", cut.Markup, StringComparison.Ordinal);
        Assert.False(cut.Instance.CanSubmit);
    }

    [Fact]
    public async Task TheChoiceTakenBack_LeavesNothingToSend()
    {
        var cut = await RenderAsync();
        await ChooseAsync(cut, 8);
        await ChooseAsync(cut, null);

        Assert.DoesNotContain("MoveServerFollows", cut.Markup, StringComparison.Ordinal);
        Assert.False(cut.Instance.CanSubmit);
    }

    [Fact]
    public void EveryBlockerAndRefusal_HasItsSentence_InBothLanguages()
    {
        var keys = Enum.GetNames<ServerMoveBlockerKind>().Select(kind => $"ServerMoveBlocker_{kind}")
            .Concat([ServerMoveRefusalCodes.InUse, ServerMoveRefusalCodes.AlreadyMoved, ServerMoveRefusalCodes.SameOrganization, "MoveServerTags"]);
        foreach (var culture in new[] { "en", "fr-FR" })
            Assert.All(keys, key => Assert.False(string.IsNullOrWhiteSpace(Sentence(key, culture)), key));
    }

    private static string? Sentence(string key, string culture) =>
        new System.Resources.ResourceManager("Aetheus.Front.Resources.AppStrings", typeof(Aetheus.Front.Resources.AppStrings).Assembly)
            .GetString(key, System.Globalization.CultureInfo.GetCultureInfo(culture));
}
