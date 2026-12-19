// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Front.Components.Pipelines;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using OmniEurope.Blazor.Components;

namespace Aetheus.Front.Tests.Pages.Pipelines;

/// <summary>Recette R-40: a pipeline started after another one, in the planner. Its block says which pipeline it follows and
/// its menu asks for "Start after..." or "Schedule at a fixed time"; the "Start after..." dialog offers the pipelines of the
/// same organization the reader can see and writes through <c>PUT api/pipelines/{id}/after</c>. Driven against a mocked
/// HTTP API and the real English resources: the real write is proved by the back-end integration tests.</summary>
public sealed class PipelineScheduleAfterTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;
    private ImmediateDialogService _dialog => (ImmediateDialogService)Services.GetRequiredService<OmniDialogService>();

    public PipelineScheduleAfterTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        BunitTestHelper.UseImmediateDialogs(this);
        Services.AddSingleton<IStringLocalizer<Aetheus.Front.Resources.AppStrings>>(ResxLocalizer.English());
    }

    private static ScheduledTaskDto Chained(bool successOnly = false) => new()
    {
        PipelineId = 20,
        PipelineName = "astranya-nightly",
        Enabled = true,
        DurationMinutes = 30,
        AfterPipelineName = "atlas-nightly",
        AfterProjectName = "Atlas",
        AfterPipelineId = 10,
        AfterSuccessOnly = successOnly
    };

    private static ScheduledTaskDto Scheduled() => new()
    {
        PipelineId = 20,
        PipelineName = "astranya-nightly",
        Enabled = true,
        CronExpression = "0 0 2 * * *",
        Frequency = ScheduleFrequency.EveryEvening,
        Hour = 2,
        Minute = 0
    };

    private IRenderedComponent<PipelineScheduleBlockInfo> RenderInfo(ScheduledTaskDto task, bool canWrite = true) =>
        Render<PipelineScheduleBlockInfo>(parameters => parameters.Add(info => info.Task, task).Add(info => info.CanWrite, canWrite));

    [Fact]
    public void AChainedBlock_SaysWhichPipelineItFollows()
    {
        Assert.Equal("After a success of atlas-nightly",
            RenderInfo(Chained(successOnly: true)).Find("[data-testid='schedule-info-after']").TextContent.Trim());
        Assert.Equal("After atlas-nightly", RenderInfo(Chained()).Find("[data-testid='schedule-info-after']").TextContent.Trim());
        Assert.Empty(RenderInfo(Scheduled()).FindAll("[data-testid='schedule-info-after']"));
    }

    [Theory]
    [InlineData("Start after...", PipelineScheduleTaskAction.StartAfter)]
    [InlineData("Schedule at a fixed time", PipelineScheduleTaskAction.FixedTime)]
    public void TheBlockMenu_ClosesWithTheActionAsked(string item, PipelineScheduleTaskAction action)
    {
        var cut = RenderInfo(Chained());

        cut.FindMenuItem(item)!.Click();

        var request = Assert.IsType<PipelineScheduleTaskRequest>(_dialog.LastCloseResult);
        Assert.Equal((20, action), (request.Task.PipelineId, request.Action));
    }

    [Fact]
    public void TheBlockMenu_OfAScheduledPipeline_ChangesItsFrequency_AndIsDisabledWithoutTheRight()
    {
        var cut = RenderInfo(Scheduled(), canWrite: false);

        Assert.NotNull(cut.FindMenuItem("Change frequency"));
        var startAfter = cut.FindMenuItem("Start after...")!;
        Assert.True(startAfter.HasAttribute("disabled") || startAfter.GetAttribute("aria-disabled") == "true");
    }

    [Fact]
    public void TheDialog_OffersThePipelinesOfTheOrganization_AndWritesTheLink()
    {
        _handler.SetPaginatedJsonResponse("api/pipelines/fleet", new List<PipelineFleetItemDto>
        {
            new() { PipelineId = 20, PipelineName = "astranya-nightly", OwnerName = "Astranya", OrganizationId = 4 },
            new() { PipelineId = 10, PipelineName = "atlas-nightly", OwnerName = "Atlas", OrganizationId = 4 },
            new() { PipelineId = 30, PipelineName = "foreign-nightly", OwnerName = "Elsewhere", OrganizationId = 9 }
        });
        _handler.SetJsonResponse(HttpMethod.Put, "api/pipelines/20/after", new PipelineDto { Id = 20, Name = "astranya-nightly" });
        var cut = Render<PipelineScheduleAfterDialog>(parameters => parameters
            .Add(dialog => dialog.Item, Scheduled())
            .Add(dialog => dialog.OrganizationId, 4));
        cut.WaitForState(() => cut.FindAll("#schedule-after-upstream").Count > 0, BunitTestHelper.AsyncRenderWait);
        Assert.True(cut.Find("[data-testid='schedule-after-save']").HasAttribute("disabled"));

        cut.Find("#schedule-after-upstream").Click();
        cut.WaitForState(() => cut.FindAll("[role='option']").Count > 0, BunitTestHelper.AsyncRenderWait);
        // Neither the pipeline itself nor one of another organization is offered.
        Assert.Equal(["Atlas / atlas-nightly"], cut.FindAll("[role='option']").Select(option => option.TextContent.Trim()).ToList());
        cut.Find("[role='option']").Click();
        cut.Find("form").Submit();

        cut.WaitForAssertion(() => Assert.Equal(1, _dialog.CloseCount), BunitTestHelper.AsyncRenderWait);
        var put = Assert.Single(_handler.RequestDetails, request => request.Method == "PUT");
        Assert.EndsWith("api/pipelines/20/after", put.Url, StringComparison.Ordinal);
        var sent = JsonSerializer.Deserialize<UpdatePipelineAfterRequest>(put.Body!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal((10, "completed", "0 0 2 * * *", true), (sent.UpstreamPipelineId, sent.When, sent.ExpectedCronExpression, sent.ExpectedEnabled));
        Assert.True(Assert.IsType<PipelineScheduleDialogResult>(_dialog.LastCloseResult).Saved);
    }

    [Fact]
    public void TheDialog_OnAChainedPipeline_StartsOnItsLink_AndExpectsItNotScheduled()
    {
        _handler.SetPaginatedJsonResponse("api/pipelines/fleet", new List<PipelineFleetItemDto>
        {
            new() { PipelineId = 10, PipelineName = "atlas-nightly", OwnerName = "Atlas", OrganizationId = 4 }
        });
        _handler.SetJsonResponse(HttpMethod.Put, "api/pipelines/20/after", new PipelineDto { Id = 20, Name = "astranya-nightly" });
        var cut = Render<PipelineScheduleAfterDialog>(parameters => parameters
            .Add(dialog => dialog.Item, Chained(successOnly: true))
            .Add(dialog => dialog.OrganizationId, 4));
        cut.WaitForState(() => cut.FindAll("#schedule-after-upstream").Count > 0, BunitTestHelper.AsyncRenderWait);

        cut.Find("form").Submit();

        cut.WaitForAssertion(() => Assert.Equal(1, _dialog.CloseCount), BunitTestHelper.AsyncRenderWait);
        var put = Assert.Single(_handler.RequestDetails, request => request.Method == "PUT");
        var sent = JsonSerializer.Deserialize<UpdatePipelineAfterRequest>(put.Body!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal((10, "success", false), (sent.UpstreamPipelineId, sent.When, sent.ExpectedEnabled));
    }
}
