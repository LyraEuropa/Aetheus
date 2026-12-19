// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Projects.ProjectDetailSections;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Projects;

/// <summary>
/// O-20: the project logs page and the project board follow their data without a reload. Both join the scoped Project
/// feed of the entities hub and read again on their own event for their project: <c>ProjectLogsChanged</c> (new lines of a
/// pipeline task of the project, or the end of one of its runs) and <c>WorkItemsChanged</c> (an item created, changed,
/// moved or deleted elsewhere).
/// </summary>
public sealed class ProjectSectionsLiveTests : BunitContext
{
    private const int Pid = 1;
    private readonly BunitTestHelper.TestHandler _handler;

    public ProjectSectionsLiveTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        this.UseInMemoryHubs();
        Services.GetRequiredService<PermissionService>().SetPermissions([], isAdmin: true);
    }

    private InMemoryHubServer Entities => this.Hub("entities");

    private int Reads(string url) =>
        _handler.RequestsSnapshot().Count(r => r.Method == "GET" && r.Url.Contains(url, StringComparison.Ordinal));

    private static PaginatedResult<TaskLogDto> LogPage(params TaskLogDto[] items) => new() { Items = [.. items], TotalCount = items.Length };

    private static List<WorkItemBoardColumn> Board(params string[] titles) =>
    [
        new()
        {
            Status = WorkItemStatus.New,
            Items = [.. titles.Select((title, index) => new WorkItemDto
                { Id = index + 1, ProjectId = Pid, Title = title, Type = WorkItemType.Task, Status = WorkItemStatus.New })]
        }
    ];

    [Fact]
    public async Task TheProjectLogsPage_ShowsTheNewLines_WhenTheProjectLogsChange()
    {
        _handler.SetJsonResponse("api/projects/1/logs", LogPage(new TaskLogDto { Id = 1, Message = "Deploy started", Level = TaskLogLevel.Info }));
        var cut = Render<ProjectLogsSection>(p => p.Add(x => x.ProjectId, Pid));
        await Entities.WhenInvokedAsync("JoinEntityUpdates");
        Assert.Equal([(int)ResourceType.Project], Entities.IntArguments("JoinEntityUpdates"));
        cut.WaitForAssertion(() => Assert.Contains("Deploy started", cut.Markup));
        _handler.SetJsonResponse("api/projects/1/logs", LogPage(
            new TaskLogDto { Id = 2, Message = "Pushing image", Level = TaskLogLevel.Info },
            new TaskLogDto { Id = 1, Message = "Deploy started", Level = TaskLogLevel.Info }));

        await Entities.PushAsync(OperationalRealtimeEvents.ProjectLogsChanged, Pid);

        cut.WaitForAssertion(() => Assert.Contains("Pushing image", cut.Markup), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task TheProjectLogsPage_IgnoresAnotherProject_AndAnotherEvent()
    {
        _handler.SetJsonResponse("api/projects/1/logs", LogPage());
        Render<ProjectLogsSection>(p => p.Add(x => x.ProjectId, Pid));
        await Entities.WhenInvokedAsync("JoinEntityUpdates");
        await _handler.WhenGetAsync("api/projects/1/logs");
        var before = Reads("api/projects/1/logs");

        await Entities.PushAsync(OperationalRealtimeEvents.ProjectLogsChanged, 2);
        await Entities.PushAsync(OperationalRealtimeEvents.WorkItemsChanged, Pid);
        await Task.Delay(EntityOperationalFeed.CoalesceWindowMs + 500, Xunit.TestContext.Current.CancellationToken);

        Assert.Equal(before, Reads("api/projects/1/logs"));
    }

    [Fact]
    public async Task TheBoard_ShowsAnItemCreatedElsewhere_WithoutAReload()
    {
        _handler.SetJsonResponse("api/work-items/board/1", Board("Design login"));
        var cut = Render<ProjectBoardSection>(p => p.Add(x => x.ProjectId, Pid));
        await Entities.WhenInvokedAsync("JoinEntityUpdates");
        Assert.Equal([(int)ResourceType.Project], Entities.IntArguments("JoinEntityUpdates"));
        cut.WaitForAssertion(() => Assert.Contains("Design login", cut.Markup));
        _handler.SetJsonResponse("api/work-items/board/1", Board("Design login", "Write the API"));

        await Entities.PushAsync(OperationalRealtimeEvents.WorkItemsChanged, Pid);

        cut.WaitForAssertion(() => Assert.Contains("Write the API", cut.Markup), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task TheBoard_IgnoresTheItemsOfAnotherProject()
    {
        _handler.SetJsonResponse("api/work-items/board/1", Board("Design login"));
        Render<ProjectBoardSection>(p => p.Add(x => x.ProjectId, Pid));
        await Entities.WhenInvokedAsync("JoinEntityUpdates");
        await _handler.WhenGetAsync("api/work-items/board/1");
        var before = Reads("api/work-items/board/1");

        await Entities.PushAsync(OperationalRealtimeEvents.WorkItemsChanged, 2);
        await Task.Delay(EntityOperationalFeed.CoalesceWindowMs + 500, Xunit.TestContext.Current.CancellationToken);

        Assert.Equal(before, Reads("api/work-items/board/1"));
    }
}
