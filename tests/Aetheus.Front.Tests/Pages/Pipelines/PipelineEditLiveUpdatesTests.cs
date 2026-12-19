// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Pipelines;
using Aetheus.Front.Tests.Services;
using Aetheus.Front.Tests.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Front.Tests.Pages.Pipelines;

/// <summary>
/// The pipeline edit page's live updates against connections whose start waits for the test: a stop (the page
/// left, reset for another pipeline, or a deletion) while a start is pending takes both connections, and the
/// start that resumes afterwards joins nothing through them and opens nothing more.
/// </summary>
public sealed class PipelineEditLiveUpdatesTests
{
    private readonly GatedHubConnectionFactory _hubs =
        new(new AuthStateProvider(new FakeJsRuntime(), NullLogger<AuthStateProvider>.Instance));

    private PipelineEditLiveUpdates LiveUpdates(int? pipelineId = 5) =>
        new(_hubs, NullLogger.Instance, () => pipelineId, () => [], () => Task.CompletedTask,
            () => Task.CompletedTask, callback => callback());

    // A start that wrongly opens one more connection waits on its gated start for ever: the test fails on the
    // timeout instead of hanging.
    private static Task Ended(Task start) =>
        start.WaitAsync(TimeSpan.FromSeconds(30), Xunit.TestContext.Current.CancellationToken);

    [Fact]
    public async Task StoppedWhileTheRunsHubStarts_JoinsNothing_AndOpensNoDefinitionSync()
    {
        await using var live = LiveUpdates();
        var start = live.StartAsync();
        await _hubs.WhenStartingAsync(0);
        var runs = _hubs.Created[0];

        await live.StopAsync();
        runs.ReleaseStart();
        await Ended(start);

        Assert.True(runs.Disposed);
        Assert.DoesNotContain(runs.Invoked, invocation => invocation.Method == "JoinPipelineUpdatesGroup");
        // The definition sync is not opened for a page that no longer follows this pipeline.
        Assert.Single(_hubs.Created);
    }

    [Fact]
    public async Task DisposedWhileTheDefinitionSyncStarts_JoinsNothing_AndNothingOpensAfterwards()
    {
        var live = LiveUpdates();
        var start = live.StartAsync();
        await _hubs.WhenStartingAsync(0);
        _hubs.Created[0].ReleaseStart();
        await _hubs.WhenStartingAsync(1);
        var definition = _hubs.Created[1];

        await live.DisposeAsync();
        definition.ReleaseStart();
        await Ended(start);

        Assert.True(_hubs.Created[0].Disposed);
        Assert.True(definition.Disposed);
        Assert.DoesNotContain(definition.Invoked, invocation => invocation.Method == "JoinEntityUpdates");
        // Left: a start asked afterwards (a load that resumes after DisposeAsync) opens no connection.
        await live.StartAsync();
        Assert.Equal(2, _hubs.Created.Count);
    }

    [Fact]
    public async Task RestartedWhileAStaleStartIsPending_TheStaleStartOpensNothing_AndTheNewOneOpensBoth()
    {
        await using var live = LiveUpdates();
        var stale = live.StartAsync();
        await _hubs.WhenStartingAsync(0);
        await live.StopAsync();
        // A deletion refused by the API reopens the live updates while the first start is still pending.
        var restart = live.StartAsync();
        await _hubs.WhenStartingAsync(1);

        _hubs.Created[0].ReleaseStart();
        await Ended(stale);
        Assert.Equal(2, _hubs.Created.Count);
        Assert.False(_hubs.Created[1].Disposed);

        _hubs.Created[1].ReleaseStart();
        await _hubs.WhenStartingAsync(2);
        _hubs.Created[2].ReleaseStart();
        await Ended(restart);
        Assert.Equal(3, _hubs.Created.Count);
        Assert.Contains(_hubs.Created[1].Invoked, invocation => invocation.Method == "JoinPipelineUpdatesGroup");
        Assert.Contains(_hubs.Created[2].Invoked, invocation => invocation.Method == "JoinEntityUpdates");
    }

    [Fact]
    public async Task WithoutAPipeline_NothingIsOpened()
    {
        await using var live = LiveUpdates(pipelineId: null);
        await live.StartAsync();
        await live.SyncGroupsAsync();
        Assert.Empty(_hubs.Created);
    }
}
