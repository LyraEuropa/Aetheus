// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Projects;

/// <summary>
/// The gate is one database lock. A reader checks that no request runs and works while it holds the lock; the runner
/// takes the same lock to mark its request running. So no rewrite starts under a reader, and no reader starts under
/// a rewrite. The lock is not held during the rewrite itself: readers are turned away, not kept waiting.
/// </summary>
public sealed class PurgedTablesGate(
    ReclaimSpaceQueue queue, IPostgresLeaderLease lease, PurgedTablesTurn turn) : IPurgedTablesGate
{
    internal const string LockName = "aetheus:purged-tables";

    public async Task<bool> IsRewritingAsync(CancellationToken ct) =>
        (await queue.ReadAsync(ct).ConfigureAwait(false)).Any(task => task.State == ReclaimSpaceState.Running);

    public async Task<bool> TryRunAsync(Func<CancellationToken, Task> work, CancellationToken ct)
    {
        if (await IsRewritingAsync(ct).ConfigureAwait(false)) return false;
        var ran = false;
        await HoldAsync(async token =>
        {
            if (await IsRewritingAsync(token).ConfigureAwait(false)) return;
            await work(token).ConfigureAwait(false);
            ran = true;
        }, ct).ConfigureAwait(false);
        return ran;
    }

    public async Task HoldAsync(Func<CancellationToken, Task> work, CancellationToken ct)
    {
        await turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await lease.RunSerializedAsync(LockName, work, ct).ConfigureAwait(false);
        }
        finally
        {
            turn.Release();
        }
    }
}
