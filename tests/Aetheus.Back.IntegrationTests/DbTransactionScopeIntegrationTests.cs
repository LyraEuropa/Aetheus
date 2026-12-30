// SPDX-License-Identifier: EUPL-1.2
using System.Data.Common;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// Real relational-transaction semantics for <see cref="DbTransactionScope"/>.
/// <para>
/// The InMemory unit test (<c>Aetheus.Back.Tests/Shared/DbTransactionScopeTests.cs</c>)
/// can only assert the degenerate "no transaction was started" path: InMemory does not
/// support <c>BeginTransactionAsync</c>, so commit/rollback isolation is untestable there
/// (the file itself notes this and defers the real cases to integration tests). These tests
/// run against a genuine PostgreSQL container, so <c>Begin</c> → <c>Rollback</c> actually
/// discards writes and <c>Begin</c> → <c>Commit</c> actually persists them.
/// </para>
/// </summary>
public sealed class DbTransactionScopeIntegrationTests(PostgresFixture fixture)
    : RelationalTestBase(fixture)
{
    [Fact]
    public async Task Dispose_WithoutCommit_RollsBackTheTransaction()
    {
        // Arrange
        await ResetAndMigrateAsync();

        // Act - open a scope, write, then dispose WITHOUT committing. Disposing an
        // uncommitted relational transaction must roll it back (the ambient "unit of work
        // failed" path the services rely on).
        await using (var db = NewContext())
        {
            var sut = new DbTransactionScope(db);
            await sut.BeginTransactionAsync(ct: TestContext.Current.CancellationToken);
            db.Organizations.Add(new Organization { Name = "Leaked?", Slug = "leaked", Description = "never committed" });
            await db.SaveChangesAsync(cancellationToken: TestContext.Current.CancellationToken);
            await sut.DisposeAsync();
        }

        // Assert
        await using var verify = NewContext();
        Assert.False(await verify.Organizations.AnyAsync(o => o.Slug == "leaked", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WorkBeforeCommit_RunsOnceAtTheOutermostCommit_AndIsDroppedByARollback()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        await using var db = NewContext();
        await using var scope = new DbTransactionScope(db);
        List<string> ran = [];
        Task Note(string name) { ran.Add($"{name}:{db.Database.CurrentTransaction is not null}"); return Task.CompletedTask; }

        Assert.False(scope.TryRunBeforeCommit(_ => Note("outside")));

        await scope.BeginTransactionAsync(ct);
        await scope.BeginTransactionAsync(ct);
        Assert.True(scope.TryRunBeforeCommit(_ => Note("inner")));
        await scope.CommitAsync(ct);
        Assert.Empty(ran);
        Assert.True(scope.TryRunBeforeCommit(_ => Note("outer")));
        await scope.CommitAsync(ct);
        Assert.Equal(["inner:True", "outer:True"], ran);

        await scope.BeginTransactionAsync(ct);
        Assert.True(scope.TryRunBeforeCommit(_ => Note("rolled back")));
        await scope.RollbackAsync(ct);
        await scope.ExecuteInTransactionAsync(() => Task.CompletedTask, ct);
        Assert.Equal(2, ran.Count);
    }

    [Fact]
    public async Task FailedWorkBeforeCommit_UndoesTheWholeTransaction()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        await using var db = NewContext();
        await using var scope = new DbTransactionScope(db);

        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.ExecuteInTransactionAsync(async () =>
        {
            db.Roles.Add(new Role { Name = "Undone", Description = "its last work failed" });
            await db.SaveChangesAsync(ct);
            scope.TryRunBeforeCommit(_ => throw new InvalidOperationException("on purpose"));
        }, ct));

        Assert.False(scope.InTransaction);
        await using var verify = NewContext();
        Assert.False(await verify.Roles.AnyAsync(role => role.Name == "Undone", ct));
    }

    [Fact]
    public async Task Rollback_WithACancelledToken_StillRollsBackAndFreesTheContext()
    {
        // Arrange
        await ResetAndMigrateAsync();
        await using var db = NewContext();
        using var cancelled = new CancellationTokenSource();

        // Act - the work is aborted by a cancellation (a request abort, the host shutdown), and the same token reaches
        // the rollback: it must not be cancelled with the work, or the transaction would be left to the disposal.
        await using (var scope = new DbTransactionScope(db))
        {
            await scope.BeginTransactionAsync(ct: TestContext.Current.CancellationToken);
            db.Roles.Add(new Role { Name = "Aborted", Description = "rolled back by a cancelled token" });
            await db.SaveChangesAsync(cancellationToken: TestContext.Current.CancellationToken);
            await cancelled.CancelAsync();
            await scope.RollbackAsync(cancelled.Token);
            Assert.False(scope.InTransaction);
        }

        // Assert
        Assert.Null(db.Database.CurrentTransaction);
        await using var verify = NewContext();
        Assert.False(await verify.Roles.AnyAsync(r => r.Name == "Aborted", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Rollback_ThenNewCommittedScope_OnSameContext_PersistsOnlySecondScope()
    {
        // Arrange
        await ResetAndMigrateAsync();
        await using var db = NewContext();

        // Act - first scope rolls back, second scope (reusing the same context) commits.
        // This proves DbTransactionScope cleanly detaches its transaction on rollback so the
        // context can start a fresh, independent transaction afterwards.
        await using (var first = new DbTransactionScope(db))
        {
            await first.BeginTransactionAsync(ct: TestContext.Current.CancellationToken);
            db.Roles.Add(new Role { Name = "Discarded", Description = "rolled back" });
            await db.SaveChangesAsync(cancellationToken: TestContext.Current.CancellationToken);
            await first.RollbackAsync(ct: TestContext.Current.CancellationToken);
        }

        await using (var second = new DbTransactionScope(db))
        {
            await second.BeginTransactionAsync(ct: TestContext.Current.CancellationToken);
            db.Roles.Add(new Role { Name = "Persisted", Description = "committed" });
            await db.SaveChangesAsync(cancellationToken: TestContext.Current.CancellationToken);
            await second.CommitAsync(ct: TestContext.Current.CancellationToken);
        }

        // Assert
        await using var verify = NewContext();
        Assert.False(await verify.Roles.AnyAsync(r => r.Name == "Discarded", cancellationToken: TestContext.Current.CancellationToken));
        Assert.True(await verify.Roles.AnyAsync(r => r.Name == "Persisted", cancellationToken: TestContext.Current.CancellationToken));
    }

    /// <summary>A cancellation that reaches the COMMIT while it is being sent must neither fail it nor make Entity Framework log
    /// « An error occurred using a transaction » at Error (Transaction[20205]): once started, the COMMIT runs to its end, so the
    /// outcome is never ambiguous.</summary>
    [Fact]
    public async Task Commit_CancelledExactlyWhileTheCommitIsSent_StillCommits_WithoutAnErrorLine()
    {
        // Arrange
        await ResetAndMigrateAsync();
        var logs = new WarningLogRecorder();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        using var cancelled = new CancellationTokenSource();
        await using var db = NewLoggingContext(loggerFactory, new CancelWhenTheCommitStarts(cancelled));

        // Act - the interceptor cancels the token at the exact point Entity Framework is about to send the COMMIT.
        await using (var scope = new DbTransactionScope(db))
        {
            await scope.BeginTransactionAsync(ct: TestContext.Current.CancellationToken);
            db.Roles.Add(new Role { Name = "CommittedWhileCancelled", Description = "the COMMIT is not cancellable once started" });
            await db.SaveChangesAsync(cancellationToken: TestContext.Current.CancellationToken);
            await scope.CommitAsync(cancelled.Token);
            Assert.False(scope.InTransaction);
        }

        // Assert
        Assert.True(cancelled.IsCancellationRequested);
        Assert.Empty(logs.Since(0));
        Assert.Null(db.Database.CurrentTransaction);
        await using var verify = NewContext();
        Assert.True(await verify.Roles.AnyAsync(r => r.Name == "CommittedWhileCancelled", cancellationToken: TestContext.Current.CancellationToken));
    }

    /// <summary>Cancelled before the COMMIT started: nothing was sent, the work is undone, the caller sees the cancellation, and
    /// the context is free again (the caller's own rollback, which finds the envelope closed, has nothing left to leave behind).</summary>
    [Fact]
    public async Task Commit_CancelledBeforeTheCommitStarts_RollsBackAndThrows_WithoutAnErrorLine()
    {
        // Arrange
        await ResetAndMigrateAsync();
        var logs = new WarningLogRecorder();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        using var cancelled = new CancellationTokenSource();
        await using var db = NewLoggingContext(loggerFactory);

        // Act
        await using (var scope = new DbTransactionScope(db))
        {
            await scope.BeginTransactionAsync(ct: TestContext.Current.CancellationToken);
            db.Roles.Add(new Role { Name = "CancelledBeforeCommit", Description = "undone, never committed" });
            await db.SaveChangesAsync(cancellationToken: TestContext.Current.CancellationToken);
            await cancelled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scope.CommitAsync(cancelled.Token));
            Assert.False(scope.InTransaction);
            await scope.RollbackAsync(cancelled.Token);
        }

        // Assert
        Assert.Empty(logs.Since(0));
        Assert.Null(db.Database.CurrentTransaction);
        Assert.Empty(db.ChangeTracker.Entries());
        await using var verify = NewContext();
        Assert.False(await verify.Roles.AnyAsync(r => r.Name == "CancelledBeforeCommit", cancellationToken: TestContext.Current.CancellationToken));
    }

    private AppDbContext NewLoggingContext(ILoggerFactory loggerFactory, params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(ConnectionString)
            .UseLoggerFactory(loggerFactory)
            .AddInterceptors(interceptors)
            .Options);

    /// <summary>Cancels the token when Entity Framework is about to send the COMMIT: the exact window of the race.</summary>
    private sealed class CancelWhenTheCommitStarts(CancellationTokenSource source) : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            source.Cancel();
            return base.TransactionCommittingAsync(transaction, eventData, result, cancellationToken);
        }
    }
}
