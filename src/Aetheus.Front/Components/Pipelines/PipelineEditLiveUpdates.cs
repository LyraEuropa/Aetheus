// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Pipelines;

/// <summary>
/// The pipeline edit page's live updates: the runs connection, then the definition sync, opened once per
/// pipeline and stopped together. A stop (the page left, reset for another pipeline, or a deletion) takes
/// and clears both fields before it awaits anything, so a start still pending sees it no longer owns its
/// connection: it opens no definition sync, and after <see cref="DisposeAsync"/> nothing is opened at all.
/// </summary>
internal sealed class PipelineEditLiveUpdates(
    HubConnectionFactory hubFactory,
    ILogger logger,
    Func<int?> pipelineId,
    Func<IReadOnlyCollection<int>> activeRunIds,
    Func<Task> onRunsChanged,
    Func<Task> onDefinitionChanged,
    Func<Func<Task>, Task> invokeAsync) : IAsyncDisposable
{
    private PipelineRunsLiveConnection? _runs;
    private PipelineDefinitionLiveSync? _definition;
    private bool _disposed;

    /// <summary>Opens the runs connection, then the definition sync, unless they are already open, the
    /// page has no pipeline, or it was left. Stopped (or left) while the runs connection starts: the
    /// definition sync is not opened for a page that no longer follows this pipeline.</summary>
    public async Task StartAsync()
    {
        if (_disposed || _runs is not null || pipelineId() is not { } id) return;
        var runs = new PipelineRunsLiveConnection(hubFactory, logger, id, activeRunIds, onRunsChanged, invokeAsync);
        _runs = runs;
        await runs.StartAsync();
        if (_disposed || !ReferenceEquals(_runs, runs) || pipelineId() is not { } current) return;
        var definition = new PipelineDefinitionLiveSync(hubFactory, current, onDefinitionChanged);
        _definition = definition;
        await definition.StartAsync();
    }

    /// <summary>Joins the groups of the active runs and leaves the others; nothing once stopped.</summary>
    public Task SyncGroupsAsync() => _runs is { } runs ? runs.SyncGroupsAsync() : Task.CompletedTask;

    /// <summary>Closes both connections. Both are taken and cleared before any await, so a start still
    /// pending sees the page no longer owns them.</summary>
    public async Task StopAsync()
    {
        var runs = _runs;
        var definition = _definition;
        _runs = null;
        _definition = null;
        if (runs is not null) await runs.DisposeAsync();
        if (definition is not null) await definition.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await StopAsync();
    }
}
