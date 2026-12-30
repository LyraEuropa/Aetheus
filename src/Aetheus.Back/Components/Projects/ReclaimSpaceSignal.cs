// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Projects;

/// <summary>Wakes the worker of this backend when a request is queued, so it does not wait for its next look.
/// A worker on another backend finds the request at its next look.</summary>
public sealed class ReclaimSpaceSignal : IDisposable
{
    private readonly SemaphoreSlim _raised = new(0, 1);
    private readonly object _sync = new();

    public void Raise()
    {
        lock (_sync)
        {
            if (_raised.CurrentCount == 0) _raised.Release();
        }
    }

    public Task WaitAsync(TimeSpan atMost, CancellationToken ct) => _raised.WaitAsync(atMost, ct);

    public void Dispose() => _raised.Dispose();
}
