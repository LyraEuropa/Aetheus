// SPDX-License-Identifier: EUPL-1.2
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore.Storage;

namespace Aetheus.Back.Services;

/// <summary>
/// The one rule for a repository that owns a raw EF transaction (not <see cref="DbTransactionScope"/>), the same
/// semantics as the scope (D18-WARN-400, D18-FAIL-DEL2, D18-COMMIT-TOKEN): the cancellation token is honoured by every
/// statement of the work, never by the COMMIT once it is sent nor by a rollback. A COMMIT or ROLLBACK cancelled by the
/// token that aborted the work (a request abort, the host shutdown) makes Entity Framework log « An error occurred using a
/// transaction » (Transaction[20205]) at Error and leaves it unknown whether the server committed. Both statements are
/// short and Npgsql bounds them by the command timeout.
/// </summary>
internal static class DbContextTransactionExtensions
{
    /// <summary>Transactions this helper has already ended (its rollback for a cancelled token, or a COMMIT that went
    /// through). A repository that commits inside <c>try { } catch { rollback; throw; }</c> then reaches its catch with a
    /// transaction that is no longer usable: a second ROLLBACK would throw « This NpgsqlTransaction has completed », log
    /// Transaction[20205] at Error and replace the <see cref="OperationCanceledException"/> the caller must see. Weak keys:
    /// an entry lives exactly as long as its transaction.</summary>
    private static readonly ConditionalWeakTable<IDbContextTransaction, object> Ended = [];

    private static readonly object EndedMark = new();

    /// <summary>Commits <paramref name="transaction"/>. A token already cancelled before the COMMIT is sent undoes the work
    /// (a rollback no token can cancel) and surfaces as <see cref="OperationCanceledException"/>, so nothing is left open
    /// and nothing ambiguous is sent; once the COMMIT is sent it runs to its end. Either way, once this method has ended
    /// the transaction, a later <see cref="RollbackUncancellableAsync"/> on it has nothing left to undo and does
    /// nothing.</summary>
    internal static async Task CommitUncancellableAsync(this IDbContextTransaction transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (ct.IsCancellationRequested)
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            Ended.AddOrUpdate(transaction, EndedMark);
            ct.ThrowIfCancellationRequested();
        }

        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        Ended.AddOrUpdate(transaction, EndedMark);
    }

    /// <summary>Rolls <paramref name="transaction"/> back to its end: the token that aborted the work must not abort the
    /// rollback, which is short and is what keeps the database consistent. A transaction this helper has already ended
    /// (see <see cref="CommitUncancellableAsync"/>) is not rolled back a second time; any other rollback runs and its
    /// failure propagates.</summary>
    internal static Task RollbackUncancellableAsync(this IDbContextTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (Ended.TryGetValue(transaction, out _))
            return Task.CompletedTask;
        return transaction.RollbackAsync(CancellationToken.None);
    }
}
