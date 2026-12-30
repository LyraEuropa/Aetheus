// SPDX-License-Identifier: EUPL-1.2
using Microsoft.EntityFrameworkCore.Storage;

namespace Aetheus.Back.Services;

/// <summary>The outermost caller owns the request transaction; nested callers join it so composed
/// services can share one AppDbContext. An inner rollback invalidates the entire transaction and
/// prevents an outer commit from persisting partial work.</summary>
public sealed class DbTransactionScope(AppDbContext db) : IDbTransactionScope, IDisposable, IAsyncDisposable
{
    private IDbContextTransaction? _transaction;

    /// <summary>How many callers are inside the envelope. Only the first one owns the transaction.</summary>
    private int _depth;

    /// <summary>An inner caller rolled back, so nothing in this nesting may be committed.</summary>
    private bool _doomed;

    private readonly List<Func<CancellationToken, Task>> _beforeCommit = [];

    public bool IsRelational => db.Database.IsRelational();

    public bool InTransaction => _depth > 0 || (IsRelational && db.Database.CurrentTransaction is not null);

    public async Task BeginTransactionAsync(CancellationToken ct = default)
    {
        if (_depth++ > 0) return;

        _doomed = false;
        _beforeCommit.Clear();
        // A transaction opened outside this scope (a repository using db.Database directly) is joined
        // the same way: opening a second one on that connection is what EF refuses.
        if (db.Database.CurrentTransaction is null)
            _transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
    }

    public bool TryRunBeforeCommit(Func<CancellationToken, Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (_depth == 0) return false;
        _beforeCommit.Add(work);
        return true;
    }

    public async Task CommitAsync(CancellationToken ct = default)
    {
        if (_depth == 0) return;
        // Before the envelope closes: a failure here leaves it open, and the caller's rollback undoes everything.
        if (_depth == 1 && !_doomed) await RunBeforeCommitAsync(ct).ConfigureAwait(false);
        if (--_depth > 0) return;

        if (_doomed)
        {
            // Reached when an inner scope rolled back and its caller swallowed the failure. Committing
            // would persist the half the inner one abandoned, so the whole envelope is undone and the
            // caller is told, rather than left believing its write landed.
            await RollbackCoreAsync().ConfigureAwait(false);
            throw new InvalidOperationException(
                "An inner transaction scope rolled back, so this transaction cannot be committed.");
        }

        if (_transaction is not null)
        {
            if (ct.IsCancellationRequested)
            {
                // Cancelled before the COMMIT started: nothing was sent, so the work is undone cleanly (the same non-cancellable
                // rollback) and the caller sees the cancellation. Leaving the transaction open for the caller's rollback is not
                // possible here: the envelope is already closed, so that rollback would be a no-op.
                await RollbackCoreAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }

            // Once started, the COMMIT is not cancellable: a cancellation reaching it mid-send makes Entity Framework log
            // « An error occurred using a transaction » at Error and leaves it unknown whether the server committed. The
            // statement is short and Npgsql bounds it by the command timeout; the cancellation is still honoured by every
            // statement of the work before it.
            await _transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            await _transaction.DisposeAsync().ConfigureAwait(false);
            _transaction = null;
        }
    }

    /// <summary>Always completes the rollback: it is never cancelled by <paramref name="ct"/>. The token usually is
    /// the one that just aborted the work (a request abort, the host shutdown); a rollback cancelled by it would leave the
    /// transaction to the connection disposal and make Entity Framework log « An error occurred using a transaction » at
    /// Error for a cancellation that is not a failure. A rollback is short and is what keeps the database consistent.</summary>
    public async Task RollbackAsync(CancellationToken ct = default)
    {
        if (_depth == 0) return;

        if (--_depth > 0)
        {
            // An inner rollback cannot undo the outer work on its own; it marks the nesting so the
            // outermost commit refuses and everything is undone together.
            _doomed = true;
            return;
        }

        await RollbackCoreAsync().ConfigureAwait(false);
    }

    private async Task RunBeforeCommitAsync(CancellationToken ct)
    {
        // By index: work that runs here may add more.
        for (var i = 0; i < _beforeCommit.Count; i++)
            await _beforeCommit[i](ct).ConfigureAwait(false);
        _beforeCommit.Clear();
    }

    private async Task RollbackCoreAsync()
    {
        _doomed = false;
        _beforeCommit.Clear();
        if (_transaction is null)
        {
            // Nothing owned here (InMemory, or a transaction owned elsewhere): still drop the tracked
            // graph, since the caller's work must not survive its own rollback.
            db.ChangeTracker.Clear();
            return;
        }

        await _transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        await _transaction.DisposeAsync().ConfigureAwait(false);
        _transaction = null;
        db.ChangeTracker.Clear();
    }

    public void Dispose()
    {
        _transaction?.Dispose();
        _transaction = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_transaction is not null)
        {
            await _transaction.DisposeAsync().ConfigureAwait(false);
            _transaction = null;
        }
    }
}
