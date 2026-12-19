// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;

namespace Aetheus.Back.Components.Projects;

/// <summary> Recette R-74: the project deletions this backend runs in the background, the same pattern as
/// <see cref="ReclaimSpaceTracker"/>. A singleton: the work outlives the request that started it. The persisted mark
/// (<c>Project.DeletionStartedAt</c>) is what the users see; this only knows what runs in this process. </summary>
public sealed class ProjectDeletionTracker
{
    private readonly ConcurrentDictionary<int, Task> _running = new();

    /// <summary>Whether this backend is deleting the project right now.</summary>
    internal bool IsRunning(int projectId) => _running.ContainsKey(projectId);

    /// <summary>Starts <paramref name="work"/> off the request and forgets it once it ended. The work reports its own
    /// failures (it never throws): a fault left here would be lost.</summary>
    internal void Run(int projectId, Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? task = null;
        task = Task.Run(async () =>
        {
            // Registered before the work starts, so a test or the recovery sweep never misses a deletion that runs.
            await gate.Task.ConfigureAwait(false);
            try
            {
                await work().ConfigureAwait(false);
            }
            finally
            {
                // Only this run's entry: a later deletion of the same project keeps its own.
                _running.TryRemove(new KeyValuePair<int, Task>(projectId, task!));
            }
        });
        _running[projectId] = task;
        gate.SetResult();
    }

    /// <summary>The deletions running now, for a caller (a test) that waits for them to end.</summary>
    internal Task WhenIdleAsync() => Task.WhenAll(_running.Values);
}

/// <summary> Recette R-74: on shutdown, ApplicationStopping cancels the running deletions; this service makes the host
/// wait (bounded by the host's shutdown timeout) until they have ended their « being deleted » mark, so none is still
/// running, and none logs a failure, once the database and the loggers are disposed. </summary>
public sealed class ProjectDeletionShutdownWaiter(ProjectDeletionTracker tracker) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Returns when no deletion runs, or when the host's shutdown timeout ran out (<paramref name="cancellationToken"/>):
    /// what is left then is ended by the recovery sweep of the next backend.</summary>
    public Task StopAsync(CancellationToken cancellationToken) =>
        Task.WhenAny(tracker.WhenIdleAsync(), Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
}
