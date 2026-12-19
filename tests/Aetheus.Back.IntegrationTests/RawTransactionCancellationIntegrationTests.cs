// SPDX-License-Identifier: EUPL-1.2
using System.Data.Common;
using Aetheus.Back.Components.AgentUpdate;
using Aetheus.Back.Components.Auth;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// D18-COMMIT-TOKEN: repositories that own a raw EF transaction (not <c>DbTransactionScope</c>) follow the same rule as the
/// scope. A token already cancelled before the COMMIT leaves nothing persisted, no open transaction and no Entity Framework
/// Error line (Transaction[20205], « An error occurred using a transaction »); a token cancelled while the COMMIT is being
/// sent does not abort it; a rollback is never cancelled by the token that aborted the work.
/// <para>
/// <c>PipelineBuildNumberRepository</c> stands for the commit-at-the-end sites and <c>AgentUpdateRepository.FailWaitingAsync</c>
/// for the explicit-rollback sites: the rule itself is carried by one shared helper, and a guard test in
/// <c>Aetheus.Back.Tests</c> keeps every site of <c>src</c> on it.
/// </para>
/// </summary>
public sealed class RawTransactionCancellationIntegrationTests(PostgresFixture fixture)
    : RelationalTestBase(fixture)
{
    [Fact]
    public async Task Commit_WithATokenCancelledBeforeTheCommit_UndoesTheWork_WithoutAnErrorLine()
    {
        // Arrange
        await ResetAndMigrateAsync();
        var pipelineId = await SeedPipelineAsync();
        var logs = new WarningLogRecorder();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        using var cancelled = new CancellationTokenSource();
        await using var db = NewLoggingContext(loggerFactory, new CancelWhenTheCounterIsRead(cancelled));

        // Act - the token is cancelled once the work is done and read back, so only the COMMIT meets it.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new PipelineBuildNumberRepository(db).ReserveNextAsync(pipelineId, cancelled.Token));

        // Assert
        Assert.True(cancelled.IsCancellationRequested);
        Assert.Empty(logs.Since(0));
        Assert.Null(db.Database.CurrentTransaction);
        Assert.Equal(0, await PersistedCounterAsync(pipelineId));
        Assert.Equal(0, await OpenTransactionCountAsync());
    }

    [Fact]
    public async Task Commit_WithATokenCancelledWhileTheCommitIsSent_StillCommits_WithoutAnErrorLine()
    {
        // Arrange
        await ResetAndMigrateAsync();
        var pipelineId = await SeedPipelineAsync();
        var logs = new WarningLogRecorder();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        using var cancelled = new CancellationTokenSource();
        await using var db = NewLoggingContext(loggerFactory, new CancelWhenTheCommitStarts(cancelled));

        // Act
        var reserved = await new PipelineBuildNumberRepository(db).ReserveNextAsync(pipelineId, cancelled.Token);

        // Assert
        Assert.True(cancelled.IsCancellationRequested);
        Assert.Equal(1, reserved);
        Assert.Empty(logs.Since(0));
        Assert.Null(db.Database.CurrentTransaction);
        Assert.Equal(1, await PersistedCounterAsync(pipelineId));
    }

    [Fact]
    public async Task Rollback_WithATokenCancelledByTheWork_StillRollsBack_WithoutAnErrorLine()
    {
        // Arrange
        await ResetAndMigrateAsync();
        var logs = new WarningLogRecorder();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        using var cancelled = new CancellationTokenSource();
        await using var db = NewLoggingContext(loggerFactory, new CancelWhenAnUpdateRuns(cancelled));
        var sut = new AgentUpdateRepository(db, TimeProvider.System, NullLogger<AgentUpdateRepository>.Instance);

        // Act - no request matches: the conditional update touches nothing and the repository rolls back, with the token
        // the update just saw cancelled.
        var failed = await sut.FailWaitingAsync(999_999, "9.9.9", "code", "diagnostic", cancelled.Token);

        // Assert
        Assert.Null(failed);
        Assert.True(cancelled.IsCancellationRequested);
        Assert.Empty(logs.Since(0));
        Assert.Null(db.Database.CurrentTransaction);
        Assert.Equal(0, await OpenTransactionCountAsync());
    }

    [Fact]
    public async Task CommitInsideACatchThatRollsBack_WithATokenCancelledBeforeTheCommit_SurfacesTheCancellation_WithoutAnErrorLine()
    {
        // Arrange - AuthRepository.TryPersistServerEnrollmentAsync commits inside try { } catch { rollback; throw; }: when the
        // commit helper has already rolled back for a cancelled token, the catch must not turn the cancellation into « This
        // NpgsqlTransaction has completed » with an Error Transaction[20205] line.
        await ResetAndMigrateAsync();
        var (registrationTokenId, organizationId) = await SeedRegistrationTokenAsync();
        var logs = new WarningLogRecorder();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        using var cancelled = new CancellationTokenSource();
        var lastUpdate = new CancelOnTheSecondBulkUpdate(cancelled);
        await using var db = NewLoggingContext(loggerFactory, lastUpdate);
        var server = new Server { Name = "cancel-enroll", Hostname = "cancel-enroll", OrganizationId = organizationId };
        var bearer = new ServerToken { Server = server, TokenHash = new string('d', 64), ExpiresAt = DateTime.UtcNow.AddDays(1) };

        // Act - the token is cancelled once the last statement of the work (the UsedByServerId update) has run, so only
        // the COMMIT meets it.
        var surfaced = await Record.ExceptionAsync(() => new AuthRepository(db, TimeProvider.System)
            .TryPersistServerEnrollmentAsync(registrationTokenId, server, bearer, cancelled.Token));

        // Assert
        Assert.Equal(2, lastUpdate.BulkUpdates);
        Assert.True(cancelled.IsCancellationRequested);
        Assert.IsAssignableFrom<OperationCanceledException>(surfaced);
        Assert.Empty(logs.Since(0));
        Assert.Null(db.Database.CurrentTransaction);
        Assert.Equal(0, await OpenTransactionCountAsync());
        await using var verify = NewContext();
        Assert.False(await verify.Servers.AnyAsync(TestContext.Current.CancellationToken));
        Assert.False(await verify.RegistrationTokens
            .Where(token => token.Id == registrationTokenId)
            .Select(token => token.IsUsed)
            .SingleAsync(TestContext.Current.CancellationToken));
    }

    private AppDbContext NewLoggingContext(ILoggerFactory loggerFactory, params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(ConnectionString)
            .UseLoggerFactory(loggerFactory)
            .AddInterceptors(interceptors)
            .Options);

    private async Task<int> SeedPipelineAsync()
    {
        await using var db = NewContext();
        var pipeline = new Pipeline { Name = $"cancel-{Guid.NewGuid():N}" };
        db.Pipelines.Add(pipeline);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return pipeline.Id;
    }

    private async Task<(int RegistrationTokenId, int OrganizationId)> SeedRegistrationTokenAsync()
    {
        await using var db = NewContext();
        var organization = new Organization { Name = "Cancelled enrollment", Slug = $"cancel-{Guid.NewGuid():N}" };
        db.Organizations.Add(organization);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var registrationToken = new RegistrationToken
        {
            Token = new string('e', 64),
            OrganizationId = organization.Id,
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        };
        db.RegistrationTokens.Add(registrationToken);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return (registrationToken.Id, organization.Id);
    }

    private async Task<int> PersistedCounterAsync(int pipelineId)
    {
        await using var verify = NewContext();
        return await verify.Pipelines.AsNoTracking()
            .Where(pipeline => pipeline.Id == pipelineId)
            .Select(pipeline => pipeline.BuildCounter)
            .SingleAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Sessions of this database left inside a transaction (a connection returned to the pool with its transaction
    /// still open shows as « idle in transaction »).</summary>
    private async Task<int> OpenTransactionCountAsync()
    {
        await using var verify = NewContext();
        await using var command = verify.Database.GetDbConnection().CreateCommand();
        await verify.Database.OpenConnectionAsync(TestContext.Current.CancellationToken);
        command.CommandText =
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND state LIKE 'idle in transaction%'";
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(TestContext.Current.CancellationToken),
            System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Cancels the token once the counter has been read back, the last statement before the COMMIT.</summary>
    private sealed class CancelWhenTheCounterIsRead(CancellationTokenSource source) : DbCommandInterceptor
    {
        public override InterceptionResult DataReaderDisposing(DbCommand command,
            DataReaderDisposingEventData eventData, InterceptionResult result)
        {
            source.Cancel();
            return base.DataReaderDisposing(command, eventData, result);
        }
    }

    /// <summary>Cancels the token once a bulk update has run, so the statement that follows it is the rollback.</summary>
    private sealed class CancelWhenAnUpdateRuns(CancellationTokenSource source) : DbCommandInterceptor
    {
        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            source.Cancel();
            return base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>Cancels the token once the second bulk update has run: in a first enrollment, the claim of the registration
    /// token then the UsedByServerId update, the last statement before the COMMIT.</summary>
    private sealed class CancelOnTheSecondBulkUpdate(CancellationTokenSource source) : DbCommandInterceptor
    {
        public int BulkUpdates { get; private set; }

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
                && ++BulkUpdates == 2)
                source.Cancel();
            return base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
        }
    }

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
