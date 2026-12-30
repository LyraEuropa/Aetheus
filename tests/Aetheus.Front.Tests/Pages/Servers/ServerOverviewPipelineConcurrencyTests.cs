// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Servers.ServerDetailSections;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using LyraEuropa.Blazor.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>User decision 2026-12-21 (D21-27): the runner tab shows how many pipeline runs execute on the server at once
/// and lets an administrator change it; the page shows the value the server answered.</summary>
public sealed class ServerOverviewPipelineConcurrencyTests : BunitContext
{
    private const string ConcurrencyUrl = "api/servers/1/pipeline-concurrency";
    private readonly BunitTestHelper.TestHandler _handler;

    public ServerOverviewPipelineConcurrencyTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        BunitTestHelper.UseImmediateDialogs(this);
        ServerOverviewTabsTests.OpenTab(this, "runner");
    }

    private LyraOverlayService Toasts => Services.GetRequiredService<LyraOverlayService>();

    private IRenderedComponent<ServerOverviewSection> RenderSection(bool admin, int runs, Action<ServerDetailDto>? changed = null)
    {
        Services.GetRequiredService<PermissionService>().SetPermissions([], isAdmin: admin);
        return Render<ServerOverviewSection>(p => p
            .Add(x => x.Server, new ServerDetailDto
            {
                Id = 1,
                Name = "vps",
                Hostname = "vps",
                Type = ServerType.Normal,
                Status = ServerStatus.Online,
                Tags = [],
                Services = [],
                MaxConcurrentPipelineRuns = runs,
            })
            .Add(x => x.MetricsReceived, true)
            .Add(x => x.ServerChanged, server => changed?.Invoke(server)));
    }

    private static AngleSharp.Dom.IElement SaveButton(IRenderedComponent<ServerOverviewSection> cut) =>
        cut.Find("[data-pipeline-concurrency]").QuerySelectorAll("button").Single(button => button.TextContent.Trim() == "Save");

    [Fact]
    public void TheTile_ShowsTheServerValue_AndSaveWaitsForAChange()
    {
        var cut = RenderSection(admin: true, runs: 1);

        Assert.Equal("1", cut.Find("[data-pipeline-concurrency]").GetAttribute("data-pipeline-concurrency"));
        Assert.Equal("1", cut.Find("#server-pipeline-concurrency").GetAttribute("value"));
        Assert.True(SaveButton(cut).HasAttribute("disabled"));
    }

    [Fact]
    public async Task SavingANewValue_PostsItAndShowsTheAnsweredValue()
    {
        _handler.SetJsonResponse(ConcurrencyUrl, new ServerDto { Id = 1, MaxConcurrentPipelineRuns = 2 });
        ServerDetailDto? changed = null;
        var cut = RenderSection(admin: true, runs: 1, server => changed = server);

        await cut.Find("#server-pipeline-concurrency").ChangeAsync(new() { Value = "2" });
        await SaveButton(cut).ClickAsync(new());

        Assert.Contains(_handler.RequestDetails, request => request.Url.Contains(ConcurrencyUrl, StringComparison.Ordinal)
            && request.Body!.Contains("\"maxConcurrentPipelineRuns\":2", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, changed?.MaxConcurrentPipelineRuns);
        Assert.Equal("2", cut.Find("[data-pipeline-concurrency]").GetAttribute("data-pipeline-concurrency"));
        Assert.Equal(LyraSeverity.Success, Assert.Single(Toasts.Toasts()).Severity);
    }

    [Fact]
    public async Task ARefusedChange_IsReportedAndKeepsTheValue()
    {
        _handler.SetResponse(ConcurrencyUrl, System.Net.HttpStatusCode.Forbidden);
        var cut = RenderSection(admin: true, runs: 1);

        await cut.Find("#server-pipeline-concurrency").ChangeAsync(new() { Value = "3" });
        await SaveButton(cut).ClickAsync(new());

        Assert.Equal(LyraSeverity.Danger, Assert.Single(Toasts.Toasts()).Severity);
        Assert.Equal("1", cut.Find("[data-pipeline-concurrency]").GetAttribute("data-pipeline-concurrency"));
    }

    [Fact]
    public void AReader_SeesTheValueWithoutTheField()
    {
        var cut = RenderSection(admin: false, runs: 1);

        Assert.NotNull(cut.Find("[data-pipeline-concurrency]"));
        Assert.Empty(cut.FindAll("#server-pipeline-concurrency"));
    }
}
