// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Front.Components.Pipelines;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using LyraEuropa.Blazor.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Time.Testing;

namespace Aetheus.Front.Tests.Pages.Pipelines;

/// <summary>
/// Recette R-8, the "Genre" and "Serveur" filters of the build planner and the read-only sources (the restore-check cadence
/// and the CVE watch), driven through the page like <see cref="PipelineScheduleActionMoveTests"/>: the real scheduler and
/// the real filter bar are rendered, HTTP answers the plan, the resources are the real English ones. It proves what the
/// page reads from the URL, keeps in it, draws and says; it does not prove the browser's rendering of the bar or the
/// backend's answer (the HTTP integration test proves who gets the CVE watch).
/// </summary>
public sealed class PipelineScheduleFiltersTests : BunitContext
{
    private static readonly DateTime Now = new(2026, 11, 2, 18, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Night = new(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan PlusOne = TimeSpan.FromHours(1);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("test-plus-one", PlusOne, "Test", "Test");

    private readonly BunitTestHelper.TestHandler _handler;
    private List<ScheduledServerActionDto> _actions = Actions();
    private bool _withoutPipeline;

    public PipelineScheduleFiltersTests()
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
                Tasks = _withoutPipeline ? [] : [Pipeline()],
                ServerActions = _actions
            });
        });
    }

    private static ScheduledTaskDto Pipeline() => new()
    {
        PipelineId = 11,
        PipelineName = "evening",
        Enabled = true,
        CronExpression = "0 0 0 * * *",
        Frequency = ScheduleFrequency.EveryEvening,
        Hour = 0,
        Minute = 0,
        DurationMinutes = 30,
        IsPlanned = false,
        NextRunUtc = Night,
        Occurrences = [new() { StartUtc = Night, EndUtc = Night.AddMinutes(30) }]
    };

    private static ScheduledServerActionDto Source(
        string id, ServerActionKind kind, int sourceId, string name, int serverId, string serverName, int hour, string cron = "0 0 * * *") => new()
        {
            Id = id,
            Kind = kind,
            SourceId = sourceId,
            SourceName = name,
            ServerId = serverId,
            ServerName = serverName,
            ProjectId = kind == ServerActionKind.RkhunterScan ? null : 12,
            ProjectName = kind == ServerActionKind.RkhunterScan ? null : "Aetheus",
            CronExpression = cron,
            Frequency = ScheduleFrequency.EveryEvening,
            Hour = hour,
            Minute = 0,
            DurationMinutes = 20,
            IsPlanned = false,
            NextRunUtc = Night.AddHours(hour),
            Occurrences = [new() { StartUtc = Night.AddHours(hour), EndUtc = Night.AddHours(hour).AddMinutes(20) }],
            Movable = kind is ServerActionKind.RkhunterScan or ServerActionKind.AiTask or ServerActionKind.AppBackup
        };

    /// <summary>A scan of server 7, an AI task of a project (no server), a backup of server 8 and its restore check, and the
    /// CVE watch (one pass a day, read only).</summary>
    private static List<ScheduledServerActionDto> Actions() =>
    [
        Source("rkhunter:7", ServerActionKind.RkhunterScan, 7, string.Empty, 7, "srv-prod-01", 2),
        Source("ai:3", ServerActionKind.AiTask, 3, "review", 0, string.Empty, 3),
        Source("backup:5", ServerActionKind.AppBackup, 5, "orders", 8, "srv-db", 1),
        Source("restore:5", ServerActionKind.RestoreCheck, 5, "orders", 8, "srv-db", 4),
        Cve()
    ];

    private static ScheduledServerActionDto Cve(bool known = true) => new()
    {
        Id = "cve:0",
        Kind = ServerActionKind.CveWatch,
        DailyTime = "04:00",
        DailyTimeZoneId = "Europe/Paris",
        DurationMinutes = 5,
        IsPlanned = true,
        NextRunUtc = known ? Night.AddHours(1) : null,
        Occurrences = known
            ? [new() { StartUtc = Night.AddHours(1), EndUtc = Night.AddHours(1).AddMinutes(5) }, new() { StartUtc = Night.AddHours(2), EndUtc = Night.AddHours(2).AddMinutes(5) }]
            : [],
        Movable = false
    };

    private async Task<IRenderedComponent<PipelineSchedule>> RenderPageAsync(string query = "")
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("/pipelines/schedule" + query);
        await Services.GetRequiredService<ActiveOrganizationService>().RefreshAsync();
        var cut = Render<PipelineSchedule>();
        cut.WaitForState(() => cut.FindAll("[data-testid^='schedule-card-'], [data-testid^='schedule-server-card-']").Count > 0
            || cut.Markup.Contains("Nothing matches", StringComparison.Ordinal), BunitTestHelper.AsyncRenderWait);
        return cut;
    }

    private static string[] CardIds(IRenderedComponent<PipelineSchedule> cut) =>
        [.. cut.FindAll("[data-testid^='schedule-card-'], [data-testid^='schedule-server-card-']")
            .Select(card => card.GetAttribute("data-testid")!.Replace("schedule-server-card-", string.Empty, StringComparison.Ordinal)
                .Replace("schedule-card-", "pipeline:", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)];

    private static string[] BlockIds(IRenderedComponent<PipelineSchedule> cut) =>
        [.. cut.FindAll("[data-lyra-scheduler-appointment]")
            .Select(block => block.GetAttribute("data-lyra-scheduler-appointment")!.Split('|')[0])
            .Distinct().Order(StringComparer.Ordinal)];

    private static AngleSharp.Dom.IElement[] GenreButtons(IRenderedComponent<PipelineSchedule> cut) =>
        [.. cut.FindAll("#schedule-filter-kind button[data-genre]")];

    private static AngleSharp.Dom.IElement GenreButton(IRenderedComponent<PipelineSchedule> cut, string genre) =>
        cut.Find($"#schedule-filter-kind button[data-genre='{genre}']");

    private static ScheduledServerActionDto MachineJob() => Source("machine-job:7:0", ServerActionKind.MachineJob, 896, "logrotate.timer", 7, "srv-prod-01", 5) with
    {
        MachineJob = new MachineJobEntryDto
        {
            Source = MachineJobSource.SystemdTimer,
            Name = "logrotate.timer",
            CronExpression = "0 0 * * *",
            TimeZoneId = "Europe/Paris",
            Detail = "logrotate.timer"
        }
    };

    private static string[] Genres(IRenderedComponent<PipelineSchedule> cut) =>
        [.. GenreButtons(cut).Select(button => button.TextContent.Trim())];

    private string Url => Services.GetRequiredService<NavigationManager>().Uri;

    // ---------- the filter bar ----------

    [Fact]
    public async Task TheGenreBar_OffersEachGenre_TheCveWatchIncluded_WhenThePlanHoldsIt()
    {
        var cut = await RenderPageAsync();

        Assert.Equal(new[] { "Pipelines", "Server scans", "AI tasks", "Backups", "CVE watch" }, Genres(cut));
        Assert.Contains("All servers", cut.Find("#schedule-filter-server").InnerHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheGenreBar_HasNoCveWatchEntry_WhenThePlanLacksIt_ASiteAdminOnlyHasOne()
    {
        _actions = [.. Actions().Where(action => action.Kind != ServerActionKind.CveWatch)];

        var cut = await RenderPageAsync();

        Assert.Equal(new[] { "Pipelines", "Server scans", "AI tasks", "Backups" }, Genres(cut));
    }

    [Fact]
    public async Task TheServerList_NamesTheServersTheActionsRunOn_ByName_AndOnlyThose()
    {
        var cut = await RenderPageAsync();

        var options = cut.FindAll("#schedule-filter-server option").Select(option => option.TextContent.Trim()).ToArray();
        Assert.Equal(new[] { "All servers", "srv-db", "srv-prod-01" }, options);
    }

    // ---------- the URL ----------

    [Fact]
    public async Task WithoutAFilter_EverythingIsDrawn_ThePipelineTheScanTheAiTaskTheBackupTheRestoreCheckAndTheCveWatch()
    {
        var cut = await RenderPageAsync();

        Assert.Equal(new[] { "ai:3", "backup:5", "cve:0", "pipeline:11", "restore:5", "rkhunter:7" }, CardIds(cut));
        Assert.Equal(new[] { "11", "ai:3", "backup:5", "cve:0", "restore:5", "rkhunter:7" }, BlockIds(cut));
    }

    [Theory]
    [InlineData("pipeline", new[] { "pipeline:11" })]
    [InlineData("scan", new[] { "rkhunter:7" })]
    [InlineData("ai", new[] { "ai:3" })]
    [InlineData("backup", new[] { "backup:5", "restore:5" })]
    [InlineData("cve", new[] { "cve:0" })]
    public async Task TheKindInTheUrl_KeepsOnlyThatGenre_OnTheCards(string kind, string[] expected)
    {
        var cut = await RenderPageAsync($"?kind={kind}");

        Assert.Equal(expected, CardIds(cut));
    }

    [Fact]
    public async Task TheKindInTheUrl_KeepsOnlyThatGenre_OnTheCalendarToo()
    {
        var cut = await RenderPageAsync("?kind=cve");

        cut.WaitForAssertion(() => Assert.Equal(new[] { "cve:0" }, BlockIds(cut)), BunitTestHelper.AsyncRenderWait);
    }

    [Fact]
    public async Task TheServerInTheUrl_KeepsTheActionsOfThatServer_AndHidesThePipelinesAndTheActionsOfNoServer()
    {
        var cut = await RenderPageAsync("?server=8");

        Assert.Equal(new[] { "backup:5", "restore:5" }, CardIds(cut));
        cut.WaitForAssertion(() => Assert.Equal(new[] { "backup:5", "restore:5" }, BlockIds(cut)), BunitTestHelper.AsyncRenderWait);
    }

    [Fact]
    public async Task TheKindAndTheServerTogether_Intersect()
    {
        var cut = await RenderPageAsync("?kind=scan&server=8");

        Assert.Empty(CardIds(cut));
        Assert.Contains("Nothing matches these filters", cut.Markup, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("?kind=bogus")]
    [InlineData("?kind=PIPELINE")]
    [InlineData("?server=abc")]
    [InlineData("?server=-3")]
    [InlineData("?server=0")]
    [InlineData("?kind=&server=")]
    public async Task AnUnreadableFilterInTheUrl_MeansNotChosen_EverythingStaysDrawn(string query)
    {
        var cut = await RenderPageAsync(query);

        Assert.Equal(6, CardIds(cut).Length);
    }

    private static void ClickGenre(IRenderedComponent<PipelineSchedule> cut, string genre, string expectedStateAfter)
    {
        GenreButton(cut, genre).Click();
        cut.WaitForAssertion(() => Assert.Equal(expectedStateAfter, GenreButton(cut, genre).GetAttribute("data-state")), BunitTestHelper.AsyncRenderWait);
    }

    [Fact]
    public async Task EachGenreButton_StartsInTheDefaultState_NamedAndExplainedInWords()
    {
        var cut = await RenderPageAsync();

        var pipelines = GenreButton(cut, "pipeline");
        Assert.Equal("default", pipelines.GetAttribute("data-state"));
        Assert.Equal("mixed", pipelines.GetAttribute("aria-pressed"));
        Assert.Equal("Pipelines: Default (shown)", pipelines.GetAttribute("aria-label"));
        Assert.Contains("Default (shown). Next click: always show.", cut.Find("#schedule-filter-kind").InnerHtml, StringComparison.Ordinal);
        Assert.All(GenreButtons(cut), button => Assert.Equal("default", button.GetAttribute("data-state")));
    }

    [Fact]
    public async Task ClickingAGenreButton_CyclesShownHiddenDefault_OneHistoryEntryPerClick_AndRedrawsTheCards()
    {
        var cut = await RenderPageAsync("?view=week&date=2026-11-05");

        ClickGenre(cut, "backup", "shown");
        var button = GenreButton(cut, "backup");
        Assert.Equal("true", button.GetAttribute("aria-pressed"));
        Assert.Equal("Backups: Shown", button.GetAttribute("aria-label"));
        Assert.Contains("show=backup", Url, StringComparison.Ordinal);
        Assert.DoesNotContain("hide=", Url, StringComparison.Ordinal);
        Assert.Equal(6, CardIds(cut).Length);

        ClickGenre(cut, "backup", "hidden");
        button = GenreButton(cut, "backup");
        Assert.Equal("false", button.GetAttribute("aria-pressed"));
        Assert.Equal("Backups: Hidden", button.GetAttribute("aria-label"));
        Assert.Contains("hide=backup", Url, StringComparison.Ordinal);
        Assert.DoesNotContain("show=", Url, StringComparison.Ordinal);
        cut.WaitForAssertion(() => Assert.Equal(new[] { "ai:3", "cve:0", "pipeline:11", "rkhunter:7" }, CardIds(cut)), BunitTestHelper.AsyncRenderWait);
        Assert.Contains("view=week", Url, StringComparison.Ordinal);
        Assert.Contains("date=2026-11-05", Url, StringComparison.Ordinal);

        ClickGenre(cut, "backup", "default");
        Assert.DoesNotContain("show=", Url, StringComparison.Ordinal);
        Assert.DoesNotContain("hide=", Url, StringComparison.Ordinal);
        cut.WaitForAssertion(() => Assert.Equal(6, CardIds(cut).Length), BunitTestHelper.AsyncRenderWait);
    }

    [Fact]
    public async Task TheMachineJobs_AreHiddenByDefault_ButTheirButtonIsThere_AndOneClickShowsThem()
    {
        _actions = [.. Actions(), MachineJob()];

        var cut = await RenderPageAsync();

        Assert.Contains("Machine jobs", Genres(cut));
        var button = GenreButton(cut, "machine");
        Assert.Equal("default", button.GetAttribute("data-state"));
        Assert.Equal("Machine jobs: Default (hidden)", button.GetAttribute("aria-label"));
        Assert.DoesNotContain("machine-job:7:0", CardIds(cut));
        Assert.Equal(6, CardIds(cut).Length);

        ClickGenre(cut, "machine", "shown");

        Assert.Contains("show=machine", Url, StringComparison.Ordinal);
        cut.WaitForAssertion(() => Assert.Contains("machine-job:7:0", CardIds(cut)), BunitTestHelper.AsyncRenderWait);
        Assert.Equal(7, CardIds(cut).Length);
    }

    [Fact]
    public async Task WhenOnlyMachineJobsExist_TheDefaultHidesThemAndTheEmptyStateSaysNothingMatches()
    {
        _actions = [MachineJob()];
        _withoutPipeline = true;

        var cut = await RenderPageAsync();

        Assert.Contains("Nothing matches these filters", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EverythingHidden_ShowsTheFilteredEmptyState_AndTheButtonsStayToComeBack()
    {
        var cut = await RenderPageAsync("?hide=pipeline,scan,ai,backup,cve");

        Assert.Empty(CardIds(cut));
        Assert.Contains("Nothing matches these filters", cut.Markup, StringComparison.Ordinal);
        Assert.Equal(5, GenreButtons(cut).Length);
        Assert.All(GenreButtons(cut), button => Assert.Equal("hidden", button.GetAttribute("data-state")));
    }

    [Fact]
    public async Task TheShowAndHideInTheUrl_AreReadBack_OnTheButtonsAndTheCards()
    {
        _actions = [.. Actions(), MachineJob()];

        var cut = await RenderPageAsync("?show=machine&hide=ai,pipeline");

        Assert.Equal("shown", GenreButton(cut, "machine").GetAttribute("data-state"));
        Assert.Equal("hidden", GenreButton(cut, "ai").GetAttribute("data-state"));
        Assert.Equal("hidden", GenreButton(cut, "pipeline").GetAttribute("data-state"));
        Assert.Equal("default", GenreButton(cut, "backup").GetAttribute("data-state"));
        Assert.Equal(new[] { "backup:5", "cve:0", "machine-job:7:0", "restore:5", "rkhunter:7" }, CardIds(cut));
    }

    [Fact]
    public async Task TheLegacyKindLink_StillWorks_ThatGenreShownAndTheOthersHidden_AndTheNextClickWritesTheNewParameters()
    {
        var cut = await RenderPageAsync("?kind=backup&server=8");

        Assert.Equal("shown", GenreButton(cut, "backup").GetAttribute("data-state"));
        Assert.Equal("hidden", GenreButton(cut, "pipeline").GetAttribute("data-state"));
        Assert.Equal(new[] { "backup:5", "restore:5" }, CardIds(cut));

        // The legacy link hid the scans: the next click on them goes Hidden to Default.
        ClickGenre(cut, "scan", "default");

        Assert.DoesNotContain("kind=", Url, StringComparison.Ordinal);
        Assert.Contains("show=backup&", Url.Replace("%2C", ",", StringComparison.Ordinal) + "&", StringComparison.Ordinal);
        Assert.Contains("hide=pipeline,ai,cve,reboot,machine", Url.Replace("%2C", ",", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("server=8", Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PickingAServer_PushesItsIdInTheUrl_AndRedrawsTheCards()
    {
        var cut = await RenderPageAsync();

        // The options of the list are numbered by position: pick the one that names the server.
        var option = cut.FindAll("#schedule-filter-server option").Single(entry => entry.TextContent.Trim() == "srv-prod-01");
        cut.Find("#schedule-filter-server").Change(option.GetAttribute("value")!);

        cut.WaitForAssertion(() => Assert.Equal(new[] { "rkhunter:7" }, CardIds(cut)), BunitTestHelper.AsyncRenderWait);
        Assert.Contains("server=7", Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheBackNavigation_RestoresThePreviousFilter()
    {
        var cut = await RenderPageAsync();
        var before = Url;
        ClickGenre(cut, "pipeline", "shown");
        ClickGenre(cut, "pipeline", "hidden");
        cut.WaitForAssertion(() => Assert.DoesNotContain("pipeline:11", CardIds(cut)), BunitTestHelper.AsyncRenderWait);

        Services.GetRequiredService<NavigationManager>().NavigateTo(before);

        cut.WaitForAssertion(() => Assert.Equal(6, CardIds(cut).Length), BunitTestHelper.AsyncRenderWait);
    }

    [Fact]
    public async Task TheTiles_StayThoseOfTheWholePlan_WhateverTheFilter_AndTheCveWatchIsNoRunOfTheOrganization()
    {
        var all = await RenderPageAsync();
        var unfiltered = all.Find("[data-testid='schedule-tile-tasks']").TextContent;
        var filtered = (await RenderPageAsync("?kind=cve")).Find("[data-testid='schedule-tile-tasks']").TextContent;

        Assert.Equal(unfiltered, filtered);
        // The pipeline, the scan, the AI task, the backup and the restore check: five runs, never the CVE watch.
        Assert.StartsWith("5", all.Find("[data-testid='schedule-tile-tasks']").TextContent.Trim(), StringComparison.Ordinal);
    }

    // ---------- the read-only sources ----------

    [Fact]
    public async Task TheCveWatchCard_SaysItsDailyTimeThatItIsNotCountedAndThatItIsReadOnly_WithNoCronAndNoOverlapClaim()
    {
        var cut = await RenderPageAsync("?kind=cve");

        var card = cut.Find("[data-testid='schedule-server-card-cve:0']");
        Assert.Contains("CVE watch", card.TextContent, StringComparison.Ordinal);
        Assert.Equal("CVE watch", card.QuerySelector("[data-testid='schedule-server-kind']")!.TextContent.Trim());
        Assert.Equal("Every day at 04:00 (Europe/Paris)", card.QuerySelector("[data-testid='schedule-frequency']")!.TextContent.Trim());
        Assert.Empty(card.QuerySelectorAll("[data-testid='schedule-cron']"));
        Assert.NotNull(card.QuerySelector("[data-testid='schedule-not-counted']"));
        Assert.Equal("Read only", card.QuerySelector("[data-testid='schedule-read-only']")!.TextContent.Trim());
        Assert.Empty(card.QuerySelectorAll("[data-testid='schedule-no-overlap']"));
        Assert.Empty(card.QuerySelectorAll("[data-testid='schedule-overlap']"));
        Assert.Equal("/admin/cve-sources", card.QuerySelector("a")!.GetAttribute("href"));
    }

    [Fact]
    public async Task TheCveWatchWithNoOccurrenceInTheWindow_SaysNoRunIsComing_NoBlockIsDrawn()
    {
        _actions = [Cve(known: false)];

        var cut = await RenderPageAsync();

        Assert.Equal("No run in the coming days", cut.Find("[data-testid='schedule-server-card-cve:0'] [data-testid='schedule-next']").TextContent.Trim());
        Assert.DoesNotContain("cve:0", BlockIds(cut));
    }

    [Fact]
    public async Task TheCveWatchBlock_IsMarkedPlannedAndLocked_InWords()
    {
        var cut = await RenderPageAsync("?kind=cve");

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-lyra-scheduler-appointment]")), BunitTestHelper.AsyncRenderWait);
        var block = cut.Find("[data-lyra-scheduler-appointment^='cve:0|']");
        Assert.Contains("CVE watch · 15 min (planned, cannot be moved)", block.OuterHtml, StringComparison.Ordinal);
        Assert.Contains("schedule-block--locked", block.OuterHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DroppingTheCveWatchBlockThePlanGaveAsReadOnly_WritesNothing_AndSaysOnlyASiteAdministratorMovesIt()
    {
        var cut = await RenderPageAsync("?kind=cve");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-lyra-scheduler-appointment]")), BunitTestHelper.AsyncRenderWait);
        var block = cut.Find("[data-lyra-scheduler-appointment^='cve:0|']");
        var start = DateTimeOffset.Parse(block.GetAttribute("data-start")!, CultureInfo.InvariantCulture);
        var end = DateTimeOffset.Parse(block.GetAttribute("data-end")!, CultureInfo.InvariantCulture);
        var appointment = new LyraSchedulerAppointment(block.GetAttribute("data-lyra-scheduler-appointment")!, "block", start, end);
        var newStart = start.AddHours(2);

        await cut.InvokeAsync(() => cut.FindComponent<LyraScheduler>().Instance.OnAppointmentMove
            .InvokeAsync(new LyraSchedulerAppointmentMove(appointment, newStart, newStart + (end - start))));

        Assert.DoesNotContain(_handler.RequestDetails, request => request.Method == "PUT");
        var toast = Assert.Single(Services.GetRequiredService<LyraOverlayService>().Notifications);
        Assert.Equal("Only a site administrator can move the CVE watch.", toast.Message);
    }

    [Fact]
    public async Task TheRestoreCheckCard_IsItsOwnKind_ReadOnly_AndOpensTheBackups()
    {
        var cut = await RenderPageAsync("?kind=backup");

        var card = cut.Find("[data-testid='schedule-server-card-restore:5']");
        Assert.Contains("Restore check orders", card.TextContent, StringComparison.Ordinal);
        Assert.Equal("Restore check", card.QuerySelector("[data-testid='schedule-server-kind']")!.TextContent.Trim());
        Assert.Equal("srv-db", card.QuerySelector("[data-testid='schedule-server-name']")!.TextContent.Trim());
        Assert.Equal("/backups", card.QuerySelector("a")!.GetAttribute("href"));
        var readOnly = card.QuerySelector("[data-testid='schedule-read-only']")!;
        Assert.Equal("The restore-check cadence is changed in the backup policy, not in the planner.", readOnly.GetAttribute("title"));
    }

    [Fact]
    public async Task DroppingARestoreCheckBlock_WritesNothing_AndSaysItIsChangedInThePolicy()
    {
        var cut = await RenderPageAsync("?kind=backup");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-lyra-scheduler-appointment^='restore:5|']")), BunitTestHelper.AsyncRenderWait);
        var block = cut.Find("[data-lyra-scheduler-appointment^='restore:5|']");
        var start = DateTimeOffset.Parse(block.GetAttribute("data-start")!, CultureInfo.InvariantCulture);
        var end = DateTimeOffset.Parse(block.GetAttribute("data-end")!, CultureInfo.InvariantCulture);
        var appointment = new LyraSchedulerAppointment(block.GetAttribute("data-lyra-scheduler-appointment")!, "block", start, end);
        var newStart = start.AddHours(1);

        await cut.InvokeAsync(() => cut.FindComponent<LyraScheduler>().Instance.OnAppointmentMove
            .InvokeAsync(new LyraSchedulerAppointmentMove(appointment, newStart, newStart + (end - start))));

        Assert.DoesNotContain(_handler.RequestDetails, request => request.Method == "PUT");
        var toast = Assert.Single(Services.GetRequiredService<LyraOverlayService>().Notifications);
        Assert.Equal("The restore-check cadence is changed in the backup policy, not in the planner.", toast.Message);
    }
}
