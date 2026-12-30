// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>D21-27: what a triggered run waited for a server busy with something else, minute by minute.</summary>
public sealed class TriggeredChildWaitTests
{
    private static readonly DateTime Start = new(2026, 12, 21, 1, 0, 0, DateTimeKind.Utc);
    private const int Now = 200;

    [Fact]
    public void AStepQueuedWhileNothingOfTheChildRuns_IsAWait() =>
        Assert.Equal(60, Waited(Task(1, queued: 0, handed: 0, ended: 10), Task(1, queued: 10, handed: 70, ended: 80)));

    [Fact]
    public void AStepStillQueued_WaitsUntilNow_WhileItsAgentPolls() =>
        Assert.Equal(190, Waited(Task(1, queued: 0, handed: 0, ended: 10), Task(1, queued: 10, pollsUntil: Now + 1)));

    [Fact]
    public void AStepQueuedForAnAgentThatStoppedPolling_NoLongerWaitsForAPlace() =>
        Assert.Equal(20, Waited(Task(1, queued: 0, handed: 0, ended: 10), Task(1, queued: 10, pollsUntil: 30)));

    [Fact]
    public void AStepQueuedForAnAgentThatNeverPolled_IsNoWait() =>
        Assert.Equal(0, Waited(Task(1, queued: 0, handed: 0, ended: 10), Task(2, queued: 10)));

    // Ten steps of one stage on an agent that takes two at a time: the child works all along.
    [Fact]
    public void StepsQueuedBehindTheChildsOwnSteps_AreItsWork() =>
        Assert.Equal(0, Waited(
            Task(1, queued: 0, handed: 0, ended: 50),
            Task(1, queued: 0, handed: 50, ended: 100),
            Task(1, queued: 0, handed: 100, ended: null)));

    [Fact]
    public void AWaitCutByAStepOfTheChild_CountsOnBothSides() =>
        Assert.Equal(20 + 30, Waited(
            Task(1, queued: 0, handed: 0, ended: 10),
            Task(1, queued: 10, handed: 30, ended: 40),
            Task(1, queued: 10, handed: 70, ended: 80)));

    [Fact]
    public void WaitsOnTwoServersAtOnce_CountOnce() =>
        Assert.Equal(60, Waited(
            Task(1, queued: 0, handed: 0, ended: 10),
            Task(1, queued: 10, handed: 60, ended: 80),
            Task(2, queued: 20, handed: 70, ended: 80)));

    // The step of the other server goes on meanwhile: without the wait the child would have ended earlier all the same.
    [Fact]
    public void AWaitOnOneServer_Counts_WhileAnotherServerExecutesTheChild() =>
        Assert.Equal(40, Waited(Task(2, queued: 0, handed: 0, ended: 100), Task(1, queued: 10, handed: 50, ended: 60)));

    [Fact]
    public void TheWaitBeforeTheFirstStep_IsCountedElsewhere() =>
        Assert.Equal(0, Waited(firstHanded: 40, Task(1, queued: 0, handed: 40, ended: 50)));

    [Fact]
    public void AStepCancelledInTheQueue_WaitedUntilThen() =>
        Assert.Equal(25, Waited(Task(1, queued: 0, handed: 0, ended: 10), Task(1, queued: 10, ended: 35)));

    private static double Waited(params TriggeredChildTask[] tasks) => Waited(0, tasks);

    private static double Waited(int firstHanded, params TriggeredChildTask[] tasks) =>
        TriggeredChildWait.Since(At(firstHanded), tasks, At(Now)).TotalMinutes;

    private static TriggeredChildTask Task(int server, int queued, int? handed = null, int? ended = null, int? pollsUntil = null) =>
        new(server, At(queued), At(handed), At(ended), At(pollsUntil));

    private static DateTime At(int minute) => Start.AddMinutes(minute);

    private static DateTime? At(int? minute) => minute is { } value ? At(value) : null;
}
