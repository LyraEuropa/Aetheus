// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Front.Components.Pipelines;
using Aetheus.Front.Components.Shared;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Time.Testing;
using OmniEurope.Blazor.Components;

namespace Aetheus.Front.Tests.Pages.Pipelines;

/// <summary>
/// Recette R-39: the reader hides a task from the planner. "Hide this task" in a block's info hides every occurrence of the task,
/// on the calendar and in the cards, keeps the choice in the reader's preferences (not the URL), and the filter bar says how many
/// tasks are hidden and shows them again one by one or all. A machine job is the same task on its server whatever its place in
/// the agent's report. Driven through the page with the real scheduler and resources; the preferences are the in-memory double of
/// the per-user store, so the sync with the server is not proved here.
/// </summary>
public sealed class PipelineScheduleHiddenTasksTests : BunitContext
{
    private static readonly DateTime Now = new(2026, 11, 2, 18, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Night = new(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan PlusOne = TimeSpan.FromHours(1);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("test-plus-one", PlusOne, "Test", "Test");

    private readonly BunitTestHelper.TestHandler _handler;
    private int _jobIndex;

    public PipelineScheduleHiddenTasksTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        BunitTestHelper.UseImmediateDialogs(this);
        Services.AddSingleton<IStringLocalizer<Aetheus.Front.Resources.AppStrings>>(ResxLocalizer.English());
        var clock = new FakeTimeProvider(new DateTimeOffset(Now));
        clock.SetLocalTimeZone(Zone);
        Services.AddSingleton<TimeProvider>(clock);
        _handler.SetJsonResponse("api/organizations/me", new List<MyOrganizationDto> { new(4, "Aetheus", "aetheus", OrganizationRole.Owner) });
        _handler.SetAsyncJsonResponse(HttpMethod.Get, "api/pipelines/schedule-plan?organizationId=4", _ =>
        {
            var url = _handler.RequestsSnapshot().Last(request => request.Method == "GET" && request.Url.Contains("schedule-plan", StringComparison.Ordinal)).Url;
            var query = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query);
            static DateTime Read(string? value) =>
                DateTime.Parse(value!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
            return Task.FromResult(new SchedulePlanDto
            {
                OrganizationId = 4,
                FromUtc = Read(query["from"]),
                ToUtc = Read(query["to"]),
                Tasks = [Nightly()],
                ServerActions = [MachineJob(_jobIndex), Reboot()]
            });
        });
    }

    /// <summary>A nightly with two runs tonight, at 01:00 and 03:00 UTC.</summary>
    private static ScheduledTaskDto Nightly() => new()
    {
        PipelineId = 11,
        PipelineName = "nightly",
        Enabled = true,
        CronExpression = "0 1 * * *",
        Frequency = ScheduleFrequency.EveryEvening,
        Hour = 1,
        Minute = 0,
        DurationMinutes = 30,
        IsPlanned = false,
        NextRunUtc = Night.AddHours(1),
        Occurrences =
        [
            new() { StartUtc = Night.AddHours(1), EndUtc = Night.AddHours(1).AddMinutes(30) },
            new() { StartUtc = Night.AddHours(3), EndUtc = Night.AddHours(3).AddMinutes(30) }
        ]
    };

    /// <summary>A job of the machine srv-01 every hour, at <paramref name="index"/> in its agent's report.</summary>
    private static ScheduledServerActionDto MachineJob(int index) => new()
    {
        Id = string.Create(CultureInfo.InvariantCulture, $"machine-job:7:{index}"),
        Kind = ServerActionKind.MachineJob,
        SourceId = 7 * 128 + index,
        SourceName = "php",
        ServerId = 7,
        ServerName = "srv-01",
        CronExpression = "0 * * * *",
        Frequency = ScheduleFrequency.Custom,
        DurationMinutes = 5,
        IsPlanned = true,
        NextRunUtc = Night.AddHours(2),
        Occurrences = [new() { StartUtc = Night.AddHours(2), EndUtc = Night.AddHours(2).AddMinutes(5) }],
        Movable = false,
        MachineJob = new MachineJobEntryDto
        {
            Source = MachineJobSource.CronDirectory,
            Name = "php",
            User = "www-data",
            CronExpression = "0 * * * *",
            TimeZoneId = "Europe/Paris",
            Detail = "/etc/cron.d/webapp"
        }
    };

    private static ScheduledServerActionDto Reboot() => new()
    {
        Id = "reboot:7",
        Kind = ServerActionKind.ServerReboot,
        SourceId = 7,
        ServerId = 7,
        ServerName = "srv-01",
        CronExpression = "0 4 * * *",
        Frequency = ScheduleFrequency.EveryEvening,
        Hour = 4,
        Minute = 0,
        DurationMinutes = 10,
        IsPlanned = true,
        NextRunUtc = Night.AddHours(4),
        Occurrences = [new() { StartUtc = Night.AddHours(4), EndUtc = Night.AddHours(4).AddMinutes(10) }],
        Movable = false
    };

    private InMemoryUserPreferences Preferences => (InMemoryUserPreferences)Services.GetRequiredService<IUserPreferences>();

    private ImmediateDialogService Dialogs => (ImmediateDialogService)Services.GetRequiredService<OmniDialogService>();

    private async Task<IRenderedComponent<PipelineSchedule>> RenderPageAsync(string? url = null)
    {
        if (url is not null) Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(url);
        await Services.GetRequiredService<ActiveOrganizationService>().RefreshAsync();
        var cut = Render<PipelineSchedule>();
        cut.WaitForState(() => cut.FindAll("[data-omni-scheduler-appointment]").Count > 0, BunitTestHelper.AsyncRenderWait);
        return cut;
    }

    private static int Blocks(IRenderedComponent<PipelineSchedule> cut, string idPrefix) =>
        cut.FindAll($"[data-omni-scheduler-appointment^='{idPrefix}']").Count;

    private static async Task ClickBlockAsync(IRenderedComponent<PipelineSchedule> cut, string idPrefix)
    {
        var block = cut.Find($"[data-omni-scheduler-appointment^='{idPrefix}']");
        var appointment = new OmniSchedulerAppointment(block.GetAttribute("data-omni-scheduler-appointment")!, "block",
            DateTimeOffset.Parse(block.GetAttribute("data-start")!, CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(block.GetAttribute("data-end")!, CultureInfo.InvariantCulture));
        await cut.InvokeAsync(() => cut.FindComponent<OmniScheduler>().Instance.OnAppointmentClick.InvokeAsync(appointment));
    }

    [Fact]
    public async Task HidingAPipelineFromItsBlockInfo_HidesEveryRunOfIt_KeepsTheChoiceForTheReader_AndTheBarCountsIt()
    {
        var cut = await RenderPageAsync();
        Assert.Equal(2, Blocks(cut, "11|"));
        Assert.Empty(cut.FindAll("[data-testid='schedule-filter-hidden']"));
        Dialogs.OpenResultFor = type => type == typeof(PipelineScheduleBlockInfo) ? new HiddenScheduleTask("pipeline:11", "nightly") : null;

        await ClickBlockAsync(cut, "11|");

        cut.WaitForAssertion(() => Assert.Equal(0, Blocks(cut, "11|")));
        Assert.Equal(1, Blocks(cut, "reboot:7|"));
        Assert.Equal([new HiddenScheduleTask("pipeline:11", "nightly")], Preferences.Read<List<HiddenScheduleTask>>(PreferenceKeys.ScheduleHiddenTasks));
        Assert.Contains("Hidden tasks: 1", cut.Find("[data-testid='schedule-filter-hidden'] button").TextContent, StringComparison.Ordinal);
        // Kept for the reader, not in the URL.
        Assert.Equal("http://localhost/", Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri);
    }

    [Fact]
    public async Task TheHiddenList_ShowsATaskAgainOneByOne_AndAllAtOnce()
    {
        _jobIndex = 3;
        Preferences.Seed(PreferenceKeys.ScheduleHiddenTasks, new List<HiddenScheduleTask>
        {
            new("pipeline:11", "nightly"),
            new(ScheduleHiddenTasks.KeyOf(MachineJob(0)), "Machine job php")
        });
        // The machine jobs are hidden by default: the URL shows them, so only the hidden list holds this one back.
        var cut = await RenderPageAsync("http://localhost/pipelines/schedule?show=machine");
        Assert.Equal(0, Blocks(cut, "11|"));
        Assert.Equal(0, Blocks(cut, "machine-job:7:"));
        Assert.Equal(1, Blocks(cut, "reboot:7|"));

        await cut.InvokeAsync(() => cut.Find("[data-testid='schedule-filter-hidden'] button").Click());
        var items = cut.FindAll("[data-testid='schedule-hidden-item']");
        Assert.Equal(["nightly", "Machine job php"], items.Select(item => item.QuerySelector("span")!.TextContent));
        await cut.InvokeAsync(() => items[0].QuerySelector("[data-testid='schedule-hidden-show']")!.Click());

        cut.WaitForAssertion(() => Assert.Equal(2, Blocks(cut, "11|")));
        Assert.Equal(0, Blocks(cut, "machine-job:7:"));
        Assert.Single(Preferences.Read<List<HiddenScheduleTask>>(PreferenceKeys.ScheduleHiddenTasks)!);

        await cut.InvokeAsync(() => cut.Find("[data-testid='schedule-hidden-show-all']").Click());

        cut.WaitForAssertion(() => Assert.Equal(1, Blocks(cut, "machine-job:7:")));
        Assert.False(Preferences.Values.ContainsKey(PreferenceKeys.ScheduleHiddenTasks));
        Assert.Empty(cut.FindAll("[data-testid='schedule-filter-hidden']"));
    }

    [Fact]
    public void TheBlockInfoOfAServerAction_ClosesOnHide_WithTheTaskOfTheSameJobOnTheSameServer()
    {
        var info = Render<ServerActionBlockInfo>(parameters => parameters.Add(p => p.Action, MachineJob(5)));

        info.Find("[data-testid='schedule-info-hide']").Click();

        var hidden = Assert.IsType<HiddenScheduleTask>(Dialogs.LastCloseResult);
        Assert.Equal(ScheduleHiddenTasks.KeyOf(MachineJob(0)), hidden.Key);
        Assert.Equal("Hide this task", info.Find("[data-testid='schedule-info-hide']").TextContent.Trim());
    }

    [Fact]
    public void TheBlockInfoOfAPipeline_ClosesOnHide_WithThePipeline()
    {
        var info = Render<PipelineScheduleBlockInfo>(parameters => parameters.Add(p => p.Task, Nightly()));

        // R-40: "Hide this task" sits in the info's menu, beside "Start after..." and the fixed time.
        var hide = info.FindMenuItem("Hide this task");
        Assert.NotNull(hide);
        Assert.Equal("schedule-info-hide", hide.GetAttribute("data-testid"));
        hide.Click();

        Assert.Equal(new HiddenScheduleTask("pipeline:11", "nightly"), Dialogs.LastCloseResult);
    }

    [Fact]
    public void AMachineJob_IsTheSameTaskWhateverItsPlaceInTheReport_ButNotOnAnotherServerOrSchedule()
    {
        var key = ScheduleHiddenTasks.KeyOf(MachineJob(0));

        Assert.Equal(key, ScheduleHiddenTasks.KeyOf(MachineJob(9)));
        Assert.NotEqual(key, ScheduleHiddenTasks.KeyOf(MachineJob(0) with { ServerId = 8 }));
        Assert.NotEqual(key, ScheduleHiddenTasks.KeyOf(MachineJob(0) with { MachineJob = MachineJob(0).MachineJob! with { CronExpression = "30 * * * *" } }));
        Assert.Equal("reboot:7", ScheduleHiddenTasks.KeyOf(Reboot()));
    }

    [Fact]
    public void HidingTheSameTaskTwice_KeepsOneEntry_AndTheListIsBounded()
    {
        IReadOnlyList<HiddenScheduleTask> hidden = [];
        for (var i = 0; i < ScheduleHiddenTasks.MaxEntries + 5; i++)
            hidden = ScheduleHiddenTasks.Add(hidden, new HiddenScheduleTask($"pipeline:{i}", "p"));
        hidden = ScheduleHiddenTasks.Add(hidden, new HiddenScheduleTask("pipeline:100", "p"));

        Assert.Equal(ScheduleHiddenTasks.MaxEntries, hidden.Count);
        Assert.Equal("pipeline:5", hidden[0].Key);
    }

    [Fact]
    public async Task TheReboots_AreShownByDefault_InTheirOwnGenre()
    {
        var cut = await RenderPageAsync();

        Assert.Equal(1, Blocks(cut, "reboot:7|"));
        Assert.Equal("default", cut.Find("[data-testid='schedule-filter-genre-reboot']").GetAttribute("data-state"));
    }
}
