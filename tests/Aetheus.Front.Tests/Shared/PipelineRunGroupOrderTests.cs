// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Shared;

namespace Aetheus.Front.Tests.Shared;

/// <summary>D19-1: the dashboard's run groups read the ones in progress first, then the most recently finished; every other list keeps
/// the newest start first.</summary>
public sealed class PipelineRunGroupOrderTests
{
    private static readonly DateTime Now = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);

    private static PipelineRunDto Run(int id, PipelineStatus status, DateTime startedAt, DateTime? completedAt = null, params int[] triggered) => new()
    {
        Id = id,
        PipelineId = 1,
        PipelineName = "pipeline",
        Status = status,
        StartedAt = startedAt,
        CompletedAt = completedAt,
        Steps = [.. triggered.Select(child => new PipelineStepRunDto { Id = id * 100 + child, TriggeredRunId = child })]
    };

    private static List<PipelineRunDto> Runs() =>
    [
        Run(1, PipelineStatus.Success, Now.AddHours(-3), Now.AddHours(-1)),
        Run(2, PipelineStatus.Failed, Now.AddHours(-5), Now.AddMinutes(-30)),
        Run(3, PipelineStatus.Running, Now.AddHours(-10)),
        Run(4, PipelineStatus.Running, Now.AddHours(-1)),
        Run(5, PipelineStatus.Cancelled, Now.AddHours(-2))
    ];

    [Fact]
    public void ByCompletion_ListsTheRunsInProgressFirst_ThenTheMostRecentlyFinished()
    {
        var groups = PipelineRunTableItem.GroupRuns(Runs(), byCompletion: true);

        // 4 and 3 are running (newest start first); 2 ended 30 min ago, 1 an hour ago, 5 has no end so it counts at its start (2 h ago).
        Assert.Equal([4, 3, 2, 1, 5], groups.Select(group => group.RunId));
    }

    [Fact]
    public void ByDefault_KeepsTheNewestStartFirst_AfterTheRunsInProgress()
    {
        var groups = PipelineRunTableItem.GroupRuns(Runs());

        Assert.Equal([4, 3, 5, 1, 2], groups.Select(group => group.RunId));
    }

    [Fact]
    public void ByCompletion_AGroupIsPlacedAtTheLatestEndOfItsTree()
    {
        var runs = new List<PipelineRunDto>
        {
            Run(10, PipelineStatus.Success, Now.AddHours(-6), Now.AddHours(-5), triggered: 11),
            Run(11, PipelineStatus.Success, Now.AddHours(-5), Now.AddMinutes(-10)),
            Run(12, PipelineStatus.Success, Now.AddHours(-1), Now.AddMinutes(-20))
        };

        var groups = PipelineRunTableItem.GroupRuns(runs, byCompletion: true);

        // The parent 10 ended long ago but its child 11 ended 10 minutes ago, after 12: the group of 10 reads first.
        Assert.Equal([10, 12], groups.Select(group => group.RunId));
        Assert.Equal([11], groups[0].LinkedRuns.Select(child => child.RunId));
    }
}
