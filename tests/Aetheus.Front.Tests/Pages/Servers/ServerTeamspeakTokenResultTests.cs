// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Servers.ServerDetailSections;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>
/// A1206-3: the privilege keys are read from their own endpoint, by a Server Admin who asked for them on this page,
/// since the task's log only shows them masked.
/// </summary>
public sealed class ServerTeamspeakTokenResultTests : BunitContext
{
    private const int ServerId = 5;
    private readonly BunitTestHelper.TestHandler _handler;

    public ServerTeamspeakTokenResultTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        _handler.SetJsonResponse($"api/servers/{ServerId}/teamspeak", Teamspeak());
        _handler.SetPaginatedJsonResponse($"api/servers/{ServerId}/teamspeak/clients", Array.Empty<TeamspeakClientDto>());
        _handler.SetPaginatedJsonResponse($"api/servers/{ServerId}/teamspeak/channels", Array.Empty<TeamspeakChannelDto>());
        _handler.SetPaginatedJsonResponse($"api/servers/{ServerId}/teamspeak/bans", Array.Empty<TeamspeakBanDto>());
        _handler.SetResponse(HttpMethod.Get, $"api/servers/{ServerId}/teamspeak/tokens", System.Net.HttpStatusCode.OK);
        _handler.SetJsonResponse(HttpMethod.Get, $"api/servers/{ServerId}/teamspeak/tokens/result/77", new List<TaskLogDto>
        {
            new() { TaskId = 77, Message = "error id=0 msg=ok\ntoken=zzOne token_type=0|token=zzTwo token_type=1\nerror id=0 msg=ok" }
        });
    }

    [Theory]
    [InlineData(Permission.Write, false)]
    [InlineData(Permission.Admin, true)]
    public void TheAdministratorEntries_AreOfferedToAServerAdminOnly(Permission level, bool offered)
    {
        var cut = RenderSection(level);

        Assert.Equal(offered, cut.FindMenuItem("TeamspeakTokens") is not null);
        Assert.Equal(offered, cut.FindMenuItem("SnapshotDeploy") is not null);
        Assert.NotNull(cut.FindMenuItem("TeamspeakComplaints"));
    }

    [Fact]
    public async Task TheKeysAskedForHere_AreShownOnceTheTaskEnds_AndLeaveOnClose()
    {
        var cut = RenderSection(Permission.Admin);
        await cut.FindMenuItem("TeamspeakTokens")!.ClickAsync(new());

        await EndTokenTaskAsync(cut);

        cut.WaitForAssertion(() => Assert.Contains("zzOne", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("zzTwo", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("TeamspeakTokensShownHere", cut.Markup, StringComparison.Ordinal);

        await cut.Find("button[title='Close']").ClickAsync(new());
        Assert.DoesNotContain("zzOne", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATokenTaskNobodyAskedForHere_ReadsNoKey()
    {
        var cut = RenderSection(Permission.Admin);

        await EndTokenTaskAsync(cut);

        Assert.DoesNotContain("zzOne", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(_handler.Requests, r => r.Url.Contains("tokens/result", StringComparison.Ordinal));
    }

    private static Task EndTokenTaskAsync(IRenderedComponent<PageHeaderOutletHost> cut)
    {
        var section = cut.FindComponent<ServerTeamspeakSection>().Instance;
        return cut.InvokeAsync(() => section.HandleTaskCompletedAsync(new TaskCompletedNotification
        {
            TaskId = 77,
            ServerId = ServerId,
            TaskName = "TeamSpeak - tokenlist",
            Status = TaskExecutionStatus.Success
        }));
    }

    private static TeamspeakDataDto Teamspeak() => new() { IsInstalled = true, IsRunning = true, Version = "3.13.7", Clients = [], Channels = [], Bans = [] };

    private IRenderedComponent<PageHeaderOutletHost> RenderSection(Permission level)
    {
        Services.GetRequiredService<PermissionService>().SetPermissions(
            [new EffectivePermissionDto { ResourceType = ResourceType.Server, ResourceId = ServerId, Permission = level }], isAdmin: false);
        return this.RenderWithPageHeader<ServerTeamspeakSection>(p => p
            .Add(x => x.ServerId, ServerId)
            .Add(x => x.Server, new ServerDetailDto
            {
                Id = ServerId,
                Name = "ts-srv",
                Hostname = "10.0.0.5",
                Type = ServerType.Normal,
                Status = ServerStatus.Online,
                Tags = ["teamspeak"],
                Services = [],
                Teamspeak = Teamspeak()
            }));
    }
}
