// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore.Storage;

namespace Aetheus.Back.Tests.Services;

/// <summary>
/// D18-COMMIT-TOKEN: a transaction the commit helper has already ended is not rolled back a second time by a
/// <c>catch { rollback; throw; }</c> around the commit; any other rollback still runs and its failure still propagates.
/// The Postgres proof is <c>RawTransactionCancellationIntegrationTests</c>.
/// </summary>
public sealed class DbContextTransactionExtensionsTests
{
    [Fact]
    public async Task Rollback_AfterTheHelperRolledBackForACancelledToken_DoesNotRollBackASecondTime()
    {
        // Arrange
        var transaction = new CountingTransaction();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        // Act
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => transaction.CommitUncancellableAsync(cancelled.Token));
        await transaction.RollbackUncancellableAsync();

        // Assert
        Assert.Equal(1, transaction.Rollbacks);
        Assert.Equal(0, transaction.Commits);
    }

    [Fact]
    public async Task Rollback_AfterACommitThatWentThrough_DoesNotRollBack()
    {
        // Arrange
        var transaction = new CountingTransaction();

        // Act
        await transaction.CommitUncancellableAsync(TestContext.Current.CancellationToken);
        await transaction.RollbackUncancellableAsync();

        // Assert
        Assert.Equal(1, transaction.Commits);
        Assert.Equal(0, transaction.Rollbacks);
    }

    [Fact]
    public async Task Rollback_OfATransactionTheHelperDidNotEnd_RunsAndItsFailurePropagates()
    {
        // Arrange
        var transaction = new CountingTransaction { RollbackFailure = new InvalidOperationException("rollback failed") };

        // Act
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.RollbackUncancellableAsync());

        // Assert
        Assert.Equal("rollback failed", failure.Message);
        Assert.Equal(1, transaction.Rollbacks);
    }

    [Fact]
    public async Task Rollback_AfterAFailedCommit_StillRuns()
    {
        // Arrange - a COMMIT that throws has not been ended by the helper: the caller's rollback must still be attempted.
        var transaction = new CountingTransaction { CommitFailure = new InvalidOperationException("commit failed") };

        // Act
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => transaction.CommitUncancellableAsync(TestContext.Current.CancellationToken));
        await transaction.RollbackUncancellableAsync();

        // Assert
        Assert.Equal(1, transaction.Rollbacks);
    }

    private sealed class CountingTransaction : IDbContextTransaction
    {
        public Guid TransactionId { get; } = Guid.NewGuid();
        public int Commits { get; private set; }
        public int Rollbacks { get; private set; }
        public Exception? CommitFailure { get; init; }
        public Exception? RollbackFailure { get; init; }

        public void Commit() => throw new NotSupportedException("The helper is asynchronous only.");

        public Task CommitAsync(CancellationToken cancellationToken = default)
        {
            Commits++;
            return CommitFailure is null ? Task.CompletedTask : Task.FromException(CommitFailure);
        }

        public void Rollback() => throw new NotSupportedException("The helper is asynchronous only.");

        public Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            Rollbacks++;
            return RollbackFailure is null ? Task.CompletedTask : Task.FromException(RollbackFailure);
        }

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
