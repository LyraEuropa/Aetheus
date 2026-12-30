// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Pipelines;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using LyraEuropa.Blazor.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace Aetheus.Front.Tests.Pages.Pipelines;

/// <summary>R-44: the small info a click on a block of the planner's calendar opens: the link to the pipeline, its
/// duration (the one of its latest successful run), its latest run with its state and duration, and the gate and grade of that run.</summary>
public sealed class PipelineScheduleBlockInfoTests : BunitContext
{
    public PipelineScheduleBlockInfoTests()
    {
        BunitTestHelper.RegisterServices(this);
        BunitTestHelper.UseImmediateDialogs(this);
        Services.AddSingleton<IStringLocalizer<Aetheus.Front.Resources.AppStrings>>(ResxLocalizer.English());
    }

    private static ScheduledTaskDto Task(ScheduleLastRunDto? lastRun, bool planned = false) => new()
    {
        PipelineId = 11,
        PipelineName = "aetheus-nightly",
        Enabled = true,
        DurationMinutes = 42,
        IsPlanned = planned,
        LastRun = lastRun
    };

    private IRenderedComponent<PipelineScheduleBlockInfo> Render(ScheduledTaskDto task) =>
        Render<PipelineScheduleBlockInfo>(parameters => parameters.Add(info => info.Task, task));

    [Fact]
    public void TheInfoLinksThePipeline_AndSaysItsLastDuration()
    {
        var cut = Render(Task(null));

        Assert.Equal("pipelines/11", cut.Find("[data-testid='schedule-info-pipeline']").GetAttribute("href"));
        Assert.Equal("Last duration: 42 min", cut.Find("[data-testid='schedule-info-duration']").TextContent.Trim());
    }

    /// <summary>User decision 2026-11-25: a pipeline whose runs all failed shows how long its last run took, never the planned
    /// default; the last-run line says its real execution time and, apart, the time it waited.</summary>
    [Fact]
    public void APipelineWithNoSuccess_SaysTheDurationOfItsLastRun_AndTheLastRunItsWait()
    {
        var run = new ScheduleLastRunDto { RunId = 79, BuildNumber = 14, Status = PipelineStatus.Failed, DurationMinutes = 185, QueuedMinutes = 212 };
        var cut = Render(Task(run) with { DurationMinutes = 185, DurationSource = ScheduleDurationSource.LastRun });

        Assert.Equal("Last run duration: 3 h 05 (no successful run yet)", cut.Find("[data-testid='schedule-info-duration']").TextContent.Trim());
        Assert.Equal("3 h 05 running, plus 3 h 32 waiting", cut.Find("[data-testid='schedule-info-run-duration']").TextContent.Trim());
    }

    /// <summary>The floor of 15 minutes applies to the planned duration, never to the last run's real time.</summary>
    [Fact]
    public void AShortPipeline_IsPlannedAtTheFloor_ButItsLastRunKeepsItsRealTime()
    {
        var run = new ScheduleLastRunDto { RunId = 80, BuildNumber = 15, Status = PipelineStatus.Success, DurationMinutes = 3 };
        var cut = Render(Task(run) with { DurationMinutes = 3 });

        Assert.Equal("Last duration: 15 min", cut.Find("[data-testid='schedule-info-duration']").TextContent.Trim());
        Assert.Equal("3 min", cut.Find("[data-testid='schedule-info-run-duration']").TextContent.Trim());
    }

    [Fact]
    public void ANeverMeasuredPipeline_SaysItsDurationIsPlanned()
    {
        var cut = Render(Task(null, planned: true));

        Assert.Equal("Planned duration: 42 min (no completed run yet)", cut.Find("[data-testid='schedule-info-duration']").TextContent.Trim());
    }

    [Fact]
    public void WithoutALastRun_TheInfoSaysItNeverRan_AndShowsNoRunNorGate()
    {
        var cut = Render(Task(null));

        Assert.Equal("Never ran", cut.Find("[data-testid='schedule-info-never']").TextContent.Trim());
        Assert.Empty(cut.FindAll("[data-testid='schedule-info-run']"));
        Assert.Empty(cut.FindAll("[data-testid='schedule-info-gate']"));
    }

    [Fact]
    public void TheLastRun_IsLinked_WithItsStateAndItsDuration()
    {
        var run = new ScheduleLastRunDto { RunId = 77, BuildNumber = 12, Status = PipelineStatus.Success, DurationMinutes = 38 };

        var cut = Render(Task(run));

        var link = cut.Find("[data-testid='schedule-info-run-link']");
        Assert.Equal("/pipelines/runs/77", link.GetAttribute("href"));
        Assert.Equal("#12", link.TextContent.Trim());
        Assert.Contains("Success", cut.Find("[data-testid='schedule-info-run']").TextContent, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("38 min", cut.Find("[data-testid='schedule-info-run-duration']").TextContent.Trim());
        Assert.Empty(cut.FindAll("[data-testid='schedule-info-gate']"));
    }

    [Fact]
    public void ARunStillInProgress_HasNoDuration()
    {
        var run = new ScheduleLastRunDto { RunId = 78, BuildNumber = 13, Status = PipelineStatus.Running, DurationMinutes = null };

        var cut = Render(Task(run));

        Assert.Empty(cut.FindAll("[data-testid='schedule-info-run-duration']"));
    }

    [Fact]
    public void TheGateAndTheGradeOfTheLastRun_AreShownWhenThereIsAnAnalysis()
    {
        var run = new ScheduleLastRunDto
        {
            RunId = 77,
            BuildNumber = 12,
            Status = PipelineStatus.Failed,
            DurationMinutes = 5,
            GateStatus = AnalysisGateStatus.Blocked,
            Grade = AnalysisGrade.C
        };

        var cut = Render(Task(run));

        var gate = cut.Find("[data-testid='schedule-info-gate']");
        Assert.Contains("Blocked", gate.TextContent, StringComparison.Ordinal);
        Assert.Contains("C", gate.QuerySelector(".grade-badge")!.TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void AGateWithoutAGrade_ShowsTheGateOnly()
    {
        var run = new ScheduleLastRunDto { RunId = 77, BuildNumber = 12, Status = PipelineStatus.Success, GateStatus = AnalysisGateStatus.Passed };

        var cut = Render(Task(run));

        Assert.Contains("Passed", cut.Find("[data-testid='schedule-info-gate']").TextContent, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll("[data-testid='schedule-info-gate'] .grade-badge"));
    }
}
