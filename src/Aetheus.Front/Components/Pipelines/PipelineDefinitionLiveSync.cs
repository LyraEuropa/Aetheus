// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Pipelines;

/// <summary>Definition changes reload an unedited page through the entities hub. Unsaved edits are
/// preserved and a banner signals the external change.</summary>
internal sealed class PipelineDefinitionLiveSync(HubConnectionFactory hubFactory, int pipelineId, Func<Task> onChanged)
    : IAsyncDisposable
{
    private HubConnection? _hub;
    private bool _disposed;

    public async Task StartAsync()
    {
        // Disposed before it started (the page was left or changed pipeline): no connection is opened.
        if (_disposed) return;
        // The connection is held in a local: DisposeAsync while the start awaits disposes it, and the start
        // then joins nothing through it.
        var hub = hubFactory.Create("entities");
        _hub = hub;
        try
        {
            hub.On<ResourceType, int, string>("EntityChanged", (type, id, operation) =>
                type == ResourceType.Pipeline && id == pipelineId && operation == "Updated"
                    ? onChanged()
                    : Task.CompletedTask);
            hub.RejoinOnReconnect(async () =>
            {
                if (_disposed) return;
                await hub.InvokeAsync("JoinEntityUpdates", ResourceType.Pipeline);
                await onChanged();
            });
            await hub.StartAsync();
            if (_disposed) return;
            await hub.InvokeAsync("JoinEntityUpdates", ResourceType.Pipeline);
        }
        // A server that negotiates but whose transports all fail (or a navigation that cancels them)
        // is reported as an AggregateException of TransportFailedException: the error boundary showed on
        // the run page (E2E 2026-11-25). ExpectedFailures.IsRealtime recognises it.
        catch (Exception ex) when (ExpectedFailures.IsRealtime(ex))
        {
            // Hub unavailable: the page keeps the definition it loaded.
            hubFactory.RealtimeLogger.LogRealtimeUnavailable(ex, "pipeline definition live sync");
        }
    }

    /// <summary>
    /// True when the form differs from the pipeline as last loaded or saved. FRONT-009: the source branch
    /// counts too; <paramref name="savedSourceBranch"/> is the branch the form showed once loaded or saved
    /// (the pipeline's own, or the fallback the page resolved when it has none).
    /// </summary>
    public static bool HasUnsavedChanges(PipelineModel model, PipelineDto? saved, string? savedSourceBranch) =>
        saved is not null
        && (model.Name != saved.Name
            || (model.SourceBranch ?? string.Empty) != (savedSourceBranch ?? string.Empty)
            || (model.Description ?? string.Empty) != (saved.Description ?? string.Empty)
            || model.YamlDefinition != saved.YamlDefinition
            || model.ProjectId != saved.ProjectId
            || model.EnvironmentId != saved.EnvironmentId
            || model.ProjectServerId != saved.ProjectServerId
            || model.AiRunnerProfileId != saved.AiRunnerProfileId);

    /// <summary>
    /// SITE-FUNC-SELF-SAVE-001: the hub announces this client's own save too, often before the save's
    /// HTTP response has replaced the page's copy, so the form still looked unsaved and the page called
    /// its own change "changed elsewhere". The change is this client's when the stored pipeline is
    /// exactly what <paramref name="sent"/> (the last update this page submitted) asked for; any other
    /// stored content is a genuine remote change.
    /// </summary>
    public static bool IsOwnSave(UpdatePipelineRequest? sent, PipelineDto? stored) =>
        sent is not null && stored is not null
        && sent.Name == stored.Name
        && (sent.Description ?? string.Empty) == (stored.Description ?? string.Empty)
        && sent.YamlDefinition == stored.YamlDefinition
        && (sent.SourceBranch?.Trim() ?? string.Empty) == (stored.SourceBranch ?? string.Empty)
        && sent.ProjectId == stored.ProjectId
        && sent.EnvironmentId == stored.EnvironmentId
        && sent.ProjectServerId == stored.ProjectServerId
        && sent.AiRunnerProfileId == stored.AiRunnerProfileId;

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        var hub = _hub;
        _hub = null;
        if (hub is not null)
            await hub.DisposeAsync();
    }
}
