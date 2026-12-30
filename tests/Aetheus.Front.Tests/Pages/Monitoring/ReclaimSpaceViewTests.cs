// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Monitoring;
using Aetheus.Front.Components.Shared;
using Bunit;
using LyraEuropa.Blazor.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Monitoring;

/// <summary> « Libérer la place » is the administrators' second tab of the Supervision: it explains the action, lists
/// the purged tables, asks before queuing one, shows what each queued request waits for and how it ended. </summary>
public sealed class ReclaimSpaceViewTests : BunitContext
{
    private const long Megabyte = 1024 * 1024;
    private readonly BunitTestHelper.TestHandler _handler;
    private readonly AnsweringDialogService _dialog = new();

    public ReclaimSpaceViewTests()
    {
        _handler = BunitTestHelper.RegisterServices(this, isAdmin: true);
        Services.AddScoped<LyraDialogService>(_ => _dialog);
    }

    private static ReclaimSpaceStatusDto Status(int activeRuns = 0, params ReclaimSpaceTaskDto[] tasks) => new()
    {
        ActivePipelineRuns = activeRuns,
        Tables = [new ReclaimSpaceTableDto("AnalysisMetrics", 2_425 * Megabyte), new ReclaimSpaceTableDto("AppLogEntries", 219 * Megabyte)],
        Tasks = [.. tasks]
    };

    private static ReclaimSpaceTaskDto Task_(string table, ReclaimSpaceState state) => new()
    {
        Id = Guid.NewGuid(),
        Table = table,
        RequestedBy = "admin",
        RequestedAt = DateTime.UtcNow.AddMinutes(-5),
        State = state,
        StartedAt = state == ReclaimSpaceState.Waiting ? null : DateTime.UtcNow.AddMinutes(-2),
        CompletedAt = state is ReclaimSpaceState.Succeeded or ReclaimSpaceState.Failed ? DateTime.UtcNow : null,
        BytesBefore = 2_425 * Megabyte,
        BytesAfter = state == ReclaimSpaceState.Succeeded ? 300 * Megabyte : null
    };

    private void SetPostAnswer(ReclaimSpaceTaskDto task) =>
        _handler.SetJsonResponse(HttpMethod.Post, "api/data-storage/reclaim", new ReclaimSpaceRequestResultDto(task, false));

    [Fact]
    public void AConfirmedRequest_IsSentForTheTable_AndAnswered()
    {
        _handler.SetJsonResponse(HttpMethod.Get, "api/data-storage/reclaim", Status());
        SetPostAnswer(Task_("AnalysisMetrics", ReclaimSpaceState.Waiting));
        _dialog.Answer = true;
        var cut = Render<ReclaimSpaceView>();
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("[data-testid=reclaim-space-start]").Count));

        cut.FindAll("[data-testid=reclaim-space-start]")[0].Click();

        cut.WaitForAssertion(() => Assert.Contains(_handler.RequestDetails, request => request.Method == "POST"));
        Assert.Contains("AnalysisMetrics", _handler.RequestDetails.Single(request => request.Method == "POST").Body);
        // The confirmation was asked first (the test localizer returns the key).
        Assert.Equal("ReclaimSpaceConfirm", _dialog.LastMessage);
    }

    [Fact]
    public void ADeclinedConfirmation_SendsNothing()
    {
        _handler.SetJsonResponse("api/data-storage/reclaim", Status());
        _dialog.Answer = false;
        var cut = Render<ReclaimSpaceView>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid=reclaim-space-start]")));

        cut.FindAll("[data-testid=reclaim-space-start]")[0].Click();

        Assert.DoesNotContain(_handler.RequestDetails, request => request.Method == "POST");
    }

    [Fact]
    public void D22_AQueuedTable_ShowsWhatItWaitsFor_AndCannotBeAskedTwice()
    {
        _handler.SetJsonResponse("api/data-storage/reclaim", Status(0,
            Task_("AnalysisMetrics", ReclaimSpaceState.Running), Task_("AppLogEntries", ReclaimSpaceState.Waiting)));

        var cut = Render<ReclaimSpaceView>();

        cut.WaitForAssertion(() => Assert.Contains("ReclaimSpaceWaitsForTask", cut.Find("[data-testid=reclaim-space-waiting]").TextContent));
        Assert.Contains("ReclaimSpaceRunningSince", cut.Find("[data-testid=reclaim-space-running]").TextContent);
        Assert.All(cut.FindAll("[data-testid=reclaim-space-start]"), button => Assert.True(button.HasAttribute("disabled")));
    }

    [Fact]
    public void D22_OnlyAWaitingTask_CanBeRemoved_AndTheRemovalIsSentForIt()
    {
        var running = Task_("AnalysisMetrics", ReclaimSpaceState.Running);
        var waiting = Task_("AppLogEntries", ReclaimSpaceState.Waiting);
        _handler.SetJsonResponse(HttpMethod.Get, "api/data-storage/reclaim", Status(0, running, waiting));
        _handler.SetResponse(HttpMethod.Delete, $"api/data-storage/reclaim/{waiting.Id}", System.Net.HttpStatusCode.NoContent);
        var cut = Render<ReclaimSpaceView>();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("[data-testid=reclaim-space-remove]")));
        Assert.Empty(cut.FindAll("[data-testid=reclaim-space-running] [data-testid=reclaim-space-remove]"));
        Assert.Contains("ReclaimSpaceRemove", cut.Find("[data-testid=reclaim-space-remove]").TextContent);

        cut.Find("[data-testid=reclaim-space-remove]").Click();

        cut.WaitForAssertion(() => Assert.Contains(_handler.RequestDetails,
            request => request.Method == "DELETE" && request.Url.EndsWith(waiting.Id.ToString(), StringComparison.Ordinal)));
    }

    [Fact]
    public void D22_WhileAPipelineRuns_ARequestCanStillBeMade_AndAQueuedOneSaysItWaitsForIt()
    {
        _handler.SetJsonResponse("api/data-storage/reclaim", Status(3, Task_("AnalysisMetrics", ReclaimSpaceState.Waiting)));

        var cut = Render<ReclaimSpaceView>();

        cut.WaitForAssertion(() => Assert.Contains("ReclaimSpaceWaitsForPipelines", cut.Find("[data-testid=reclaim-space-waiting]").TextContent));
        Assert.Single(cut.FindAll("[data-testid=reclaim-space-start]"), button => !button.HasAttribute("disabled"));
    }

    [Fact]
    public async Task D22_ATaskFollowedToItsEnd_IsAnnounced_WithTheSpaceFreedOrTheReason()
    {
        var done = Task_("AnalysisMetrics", ReclaimSpaceState.Running);
        var failed = Task_("AppLogEntries", ReclaimSpaceState.Waiting);
        _handler.SetJsonResponse("api/data-storage/reclaim", Status(0, done, failed));
        var cut = Render<ReclaimSpaceView>();
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-testid=reclaim-space-running]")));

        _handler.SetJsonResponse("api/data-storage/reclaim", Status(0,
            done with { State = ReclaimSpaceState.Succeeded, CompletedAt = DateTime.UtcNow, BytesAfter = 300 * Megabyte },
            failed with { State = ReclaimSpaceState.Failed, CompletedAt = DateTime.UtcNow, Failure = ReclaimSpaceFailure.DiskFull }));
        await cut.InvokeAsync(cut.Instance.LoadAsync);
        cut.Render();

        Assert.Contains("ReclaimSpaceDoneDetail", cut.Find("[data-testid=reclaim-space-done]").TextContent);
        Assert.Contains("ReclaimSpaceFailedDetail", cut.Find("[data-testid=reclaim-space-failed]").TextContent);
    }

    [Fact]
    public void AFinishedTask_ShowsTheSizeAfterAndTheSpaceFreed()
    {
        _handler.SetJsonResponse("api/data-storage/reclaim", Status(0, Task_("AnalysisMetrics", ReclaimSpaceState.Succeeded)));

        var cut = Render<ReclaimSpaceView>();

        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-testid=reclaim-space-after]")));
        Assert.Contains("ReclaimSpaceDone", cut.Markup);
        Assert.Contains(DisplayFormatting.Size(2_125 * Megabyte), cut.Find("[data-testid=reclaim-space-freed]").TextContent);
    }

    [Fact]
    public void D22_TheAdministratorsTabs_OpenTheSpaceViewFromItsAddress()
    {
        _handler.SetJsonResponse("api/appmonitoring/summary", new AppMonitoringSummaryDto());
        _handler.SetJsonResponse("api/data-storage/projects", new ProjectStorageReportDto());
        _handler.SetJsonResponse("api/data-storage/reclaim", Status());
        Services.GetRequiredService<NavigationManager>().NavigateTo("/monitoring?tab=space");

        var cut = Render<Supervision>();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid=reclaim-space-start]")));
        Assert.Contains("ReclaimSpaceTab", cut.Markup);
        Assert.Empty(cut.FindAll(".supervision-projects-grid"));
    }

    [Fact]
    public void D22_TheFirstTab_HasTheApplicationsAndNotTheSpaceView()
    {
        _handler.SetJsonResponse("api/appmonitoring/summary", new AppMonitoringSummaryDto());
        _handler.SetJsonResponse("api/data-storage/projects", new ProjectStorageReportDto());

        var cut = Render<Supervision>();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".supervision-projects-grid")));
        Assert.NotEmpty(cut.FindAll(".supervision-tabs"));
        Assert.DoesNotContain(_handler.Requests, request => request.Url.Contains("reclaim", StringComparison.Ordinal));
    }

    private sealed class AnsweringDialogService()
        : LyraDialogService(new AppDialogs(new LyraOverlayService(), new BunitTestHelper.StubLocalizer()), new LyraOverlayService())
    {
        public bool Answer { get; set; }
        public string LastMessage { get; private set; } = string.Empty;

        public override Task<bool?> Confirm(string? message, string? title, LyraConfirmOptions? options = null)
        {
            LastMessage = message ?? string.Empty;
            return Task.FromResult<bool?>(Answer);
        }
    }

    [Fact]
    public void D22_TheViewExplainsTheAction_InFiveShortParagraphs()
    {
        _handler.SetJsonResponse("api/data-storage/reclaim", Status());

        var cut = Render<ReclaimSpaceView>();

        var explanation = cut.Find("[data-testid=reclaim-space-explanation]").TextContent;
        Assert.All(new[] { "ReclaimSpaceWhat", "ReclaimSpaceWhen", "ReclaimSpaceDuration", "ReclaimSpaceUsable", "ReclaimSpaceQueueHelp" },
            key => Assert.Contains(key, explanation));
    }
}
