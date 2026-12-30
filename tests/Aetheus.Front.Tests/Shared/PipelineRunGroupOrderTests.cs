// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Shared;

namespace Aetheus.Front.Tests.Shared;

/// <summary>D19-1, D23-1: the run groups of every list read the ones in progress first, then the most recently finished.</summary>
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
    public void ByDefault_ListsTheRunsInProgressFirst_ThenTheMostRecentlyFinished()
    {
        var groups = PipelineRunTableItem.GroupRuns(Runs());

        // 4 and 3 are running (newest start first); 2 ended 30 min ago, 1 an hour ago, 5 has no end so it counts at its start (2 h ago).
        Assert.Equal([4, 3, 2, 1, 5], groups.Select(group => group.RunId));
    }

    [Fact]
    public void ByDefault_AFinishedRoot_WithATriggeredRunStillInProgress_ReadsAmongTheGroupsInProgress()
    {
        var runs = new List<PipelineRunDto>
        {
            Run(20, PipelineStatus.Success, Now.AddHours(-9), Now.AddHours(-8), triggered: 21),
            Run(21, PipelineStatus.WaitingForApproval, Now.AddHours(-8)),
            Run(22, PipelineStatus.Success, Now.AddHours(-1), Now.AddMinutes(-5)),
            Run(23, PipelineStatus.Pending, Now.AddHours(-2))
        };

        var groups = PipelineRunTableItem.GroupRuns(runs);

        // 23 (pending, started 2 h ago) and the group of 20 (its deployment started 8 h ago) are in progress; 22 finished.
        Assert.Equal([23, 20, 22], groups.Select(group => group.RunId));
    }

    [Fact]
    public void ByDefault_AGroupIsPlacedAtTheLatestEndOfItsTree()
    {
        var runs = new List<PipelineRunDto>
        {
            Run(10, PipelineStatus.Success, Now.AddHours(-6), Now.AddHours(-5), triggered: 11),
            Run(11, PipelineStatus.Success, Now.AddHours(-5), Now.AddMinutes(-10)),
            Run(12, PipelineStatus.Success, Now.AddHours(-1), Now.AddMinutes(-20))
        };

        var groups = PipelineRunTableItem.GroupRuns(runs);

        // The parent 10 ended long ago but its child 11 ended 10 minutes ago, after 12: the group of 10 reads first.
        Assert.Equal([10, 12], groups.Select(group => group.RunId));
        Assert.Equal([11], groups[0].LinkedRuns.Select(child => child.RunId));
    }
}
