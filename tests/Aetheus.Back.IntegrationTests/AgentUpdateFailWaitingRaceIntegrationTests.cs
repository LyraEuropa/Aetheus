// SPDX-License-Identifier: EUPL-1.2
using System.Data.Common;
using Aetheus.Back.Components.AgentUpdate;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// D16-18b: refusing a waiting request (a scanner manifest the server cannot run) must exclude the
/// queueing of the same request by another replica (an old-version coordinator of a rolling deploy).
/// The three orders of the exclusion are reproduced on real PostgreSQL:
/// (a) the queue commits fully before the fail's UPDATE (a second context queues the request right before
/// the fail path issues its first write); (b) the queue has written the request row and not committed when
/// the fail's UPDATE runs (the fail waits on the row lock, then affects 0 rows); (c) the fail commits while
/// the queue holds an older snapshot (the queue is rejected with 40001, retries and finds the request closed).
/// Every interleaving is forced with command interceptors and semaphores, bounded by timeouts so a deadlock
/// fails fast.
/// </summary>
public sealed class AgentUpdateFailWaitingRaceIntegrationTests(PostgresFixture fixture)
    : RelationalTestBase(fixture)
{
    private const string Target = "1.0.0";
    private const int TestTimeoutMilliseconds = 120_000;
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(30);

    [Fact(Timeout = TestTimeoutMilliseconds)]
    public async Task RequestQueuedByAnotherReplicaBeforeTheFailWrite_IsNotFailedAndKeepsItsReservation()
    {
        await ResetAndMigrateAsync();
        var (requestId, serverId) = await ReserveNewRequestAsync();

        var queuedByReplica = 0;
        var interceptor = new BeforeFirstWriteInterceptor(async () =>
        {
            await using var replica = NewContext();
            var queued = await new AgentUpdateRepository(replica, TimeProvider.System)
                .TryQueueAsync(requestId, TestContext.Current.CancellationToken);
            if (queued.CreatedTask is not null) queuedByReplica++;
        });
        await using var failing = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(ConnectionString)
                .AddInterceptors(interceptor)
                .Options);

        var refused = await new AgentUpdateRepository(failing, TimeProvider.System).FailWaitingAsync(
            requestId, Target, "scanner-manifest-incompatible", "refused", TestContext.Current.CancellationToken);

        Assert.True(interceptor.Fired, "the interleaving did not happen: the test proves nothing");
        Assert.Equal(1, queuedByReplica);
        Assert.Null(refused);
        await using var verify = NewContext();
        var request = await verify.AgentUpdateRequests.AsNoTracking()
            .SingleAsync(item => item.Id == requestId, TestContext.Current.CancellationToken);
        Assert.True(request.IsActive);
        Assert.Equal(AgentUpdateRequestStatus.Queued, request.Status);
        Assert.NotNull(request.TaskId);
        Assert.Null(request.FailureCode);
        Assert.Null(request.FailureDiagnostic);
        var task = await verify.Tasks.AsNoTracking()
            .SingleAsync(item => item.ServerId == serverId && item.Operation == OperationKind.AgentSelfUpdate,
                TestContext.Current.CancellationToken);
        Assert.Equal(request.TaskId, task.Id);
        Assert.Equal(TaskExecutionStatus.Pending, task.Status);
        var server = await verify.Servers.AsNoTracking()
            .SingleAsync(item => item.Id == serverId, TestContext.Current.CancellationToken);
        Assert.True(server.AgentUpdateReserved);
        Assert.NotNull(server.AgentUpdateReservedAt);
    }

    /// <summary>Order (b): the queue has written the request row and not committed when the fail issues its
    /// UPDATE. The fail waits on the row lock; once the queue commits it re-reads the row, sees the task and
    /// affects 0 rows.</summary>
    [Fact(Timeout = TestTimeoutMilliseconds)]
    public async Task FailIssuedWhileTheQueueHoldsTheUncommittedRequestWrite_WaitsThenAffectsNothing()
    {
        await ResetAndMigrateAsync();
        var (requestId, serverId) = await ReserveNewRequestAsync();

        using var queueWritten = new SemaphoreSlim(0, 1);
        using var queueMayCommit = new SemaphoreSlim(0, 1);
        using var failStarting = new SemaphoreSlim(0, 1);
        var queueHook = new CommandHook(IsRequestUpdate)
        {
            After = async () =>
            {
                queueWritten.Release();
                await WaitAsync(queueMayCommit, "the signal to commit the queue");
            }
        };
        var failHook = new CommandHook(IsRequestUpdate)
        {
            Before = () =>
            {
                failStarting.Release();
                return Task.CompletedTask;
            }
        };
        await using var queueDb = NewContextWith(queueHook);
        await using var failDb = NewContextWith(failHook);

        var queueTask = Task.Run(() => new AgentUpdateRepository(queueDb, TimeProvider.System)
            .TryQueueAsync(requestId, TestContext.Current.CancellationToken));
        await WaitAsync(queueWritten, "the queue write", queueTask);

        var failTask = Task.Run(() => new AgentUpdateRepository(failDb, TimeProvider.System).FailWaitingAsync(
            requestId, Target, "scanner-manifest-incompatible", "refused", TestContext.Current.CancellationToken));
        await WaitAsync(failStarting, "the fail write", failTask);
        await WaitUntilABackendWaitsOnTheRequestLockAsync();
        Assert.False(failTask.IsCompleted, "the fail must be blocked by the queue's row lock");

        queueMayCommit.Release();
        var queued = await queueTask.WaitAsync(StepTimeout, TestContext.Current.CancellationToken);
        var refused = await failTask.WaitAsync(StepTimeout, TestContext.Current.CancellationToken);

        Assert.True(queueHook.AfterFired, "the interleaving did not happen: the queue never paused after its write");
        Assert.True(failHook.BeforeFired, "the interleaving did not happen: the fail never issued its write");
        Assert.NotNull(queued.CreatedTask);
        Assert.Null(refused);
        await using var verify = NewContext();
        var request = await verify.AgentUpdateRequests.AsNoTracking()
            .SingleAsync(item => item.Id == requestId, TestContext.Current.CancellationToken);
        Assert.True(request.IsActive);
        Assert.Equal(AgentUpdateRequestStatus.Queued, request.Status);
        Assert.Equal(queued.CreatedTask.Id, request.TaskId);
        Assert.Null(request.FailureCode);
        Assert.Null(request.FailureDiagnostic);
        var task = await verify.Tasks.AsNoTracking()
            .SingleAsync(item => item.ServerId == serverId && item.Operation == OperationKind.AgentSelfUpdate,
                TestContext.Current.CancellationToken);
        Assert.Equal(TaskExecutionStatus.Pending, task.Status);
        var server = await verify.Servers.AsNoTracking()
            .SingleAsync(item => item.Id == serverId, TestContext.Current.CancellationToken);
        Assert.True(server.AgentUpdateReserved);
        Assert.NotNull(server.AgentUpdateReservedAt);
    }

    /// <summary>Order (c): the queue reads the request (its Serializable snapshot is taken), then the fail
    /// writes and commits. The queue's write is rejected with 40001, the unit runs again against the closed
    /// request and creates no task.</summary>
    [Fact(Timeout = TestTimeoutMilliseconds)]
    public async Task FailCommittedWhileTheQueueHoldsAnOlderSnapshot_RejectsTheQueueWhichRetriesAndCreatesNoTask()
    {
        await ResetAndMigrateAsync();
        var (requestId, serverId) = await ReserveNewRequestAsync();

        using var queueRead = new SemaphoreSlim(0, 1);
        using var queueMayWrite = new SemaphoreSlim(0, 1);
        var queueHook = new CommandHook(IsRequestSelect)
        {
            After = async () =>
            {
                queueRead.Release();
                await WaitAsync(queueMayWrite, "the signal to let the queue write");
            }
        };
        await using var queueDb = NewContextWith(queueHook);
        var queueTask = Task.Run(() => new AgentUpdateRepository(queueDb, TimeProvider.System)
            .TryQueueAsync(requestId, TestContext.Current.CancellationToken));
        await WaitAsync(queueRead, "the queue read", queueTask);

        AgentUpdateRequest? refused;
        await using (var failDb = NewContextWith(null))
        {
            refused = await new AgentUpdateRepository(failDb, TimeProvider.System).FailWaitingAsync(
                requestId, Target, "scanner-manifest-incompatible", "refused", TestContext.Current.CancellationToken)
                .WaitAsync(StepTimeout, TestContext.Current.CancellationToken);
        }
        Assert.NotNull(refused);
        Assert.False(queueTask.IsCompleted, "the queue must still be paused on its old snapshot");

        queueMayWrite.Release();
        var queued = await queueTask.WaitAsync(StepTimeout, TestContext.Current.CancellationToken);

        Assert.True(queueHook.AfterFired, "the interleaving did not happen: the queue never paused after its read");
        Assert.Contains("40001", queueHook.FailedSqlStates);
        Assert.True(queueHook.Matches >= 2, "the queue must have run its unit again after the 40001");
        Assert.Null(queued.CreatedTask);
        Assert.False(queued.Request.IsActive);
        await using var verify = NewContext();
        var request = await verify.AgentUpdateRequests.AsNoTracking()
            .SingleAsync(item => item.Id == requestId, TestContext.Current.CancellationToken);
        Assert.False(request.IsActive);
        Assert.Equal(AgentUpdateRequestStatus.Failed, request.Status);
        Assert.Equal("scanner-manifest-incompatible", request.FailureCode);
        Assert.Null(request.TaskId);
        Assert.Empty(await verify.Tasks.AsNoTracking()
            .Where(item => item.ServerId == serverId && item.Operation == OperationKind.AgentSelfUpdate)
            .ToListAsync(TestContext.Current.CancellationToken));
        var server = await verify.Servers.AsNoTracking()
            .SingleAsync(item => item.Id == serverId, TestContext.Current.CancellationToken);
        Assert.False(server.AgentUpdateReserved);
        Assert.Null(server.AgentUpdateReservedAt);
    }

    [Fact(Timeout = TestTimeoutMilliseconds)]
    public async Task WaitingRequest_IsFailedOnceAndTheReservationReleased_ThenTheCallIsIdempotent()
    {
        await ResetAndMigrateAsync();
        var (requestId, serverId) = await ReserveNewRequestAsync();
        // ExecuteUpdate bypasses SaveChanges: the server's UpdatedAt must come from the clock the repository
        // is given, in the same write that releases the reservation.
        var failedAt = new DateTimeOffset(2031, 5, 17, 9, 30, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(failedAt);
        DateTime updatedBefore;
        await using (var before = NewContext())
        {
            updatedBefore = (await before.Servers.AsNoTracking()
                .SingleAsync(item => item.Id == serverId, TestContext.Current.CancellationToken)).UpdatedAt;
        }
        Assert.True(updatedBefore < failedAt.UtcDateTime, "the reservation must be stamped before the injected instant");

        await using (var wrongTarget = NewContext())
        {
            Assert.Null(await new AgentUpdateRepository(wrongTarget, clock).FailWaitingAsync(
                requestId, "9.9.9", "scanner-manifest-incompatible", "refused", TestContext.Current.CancellationToken));
        }
        await using (var untouched = NewContext())
        {
            var server = await untouched.Servers.AsNoTracking()
                .SingleAsync(item => item.Id == serverId, TestContext.Current.CancellationToken);
            Assert.True(server.AgentUpdateReserved);
            Assert.Equal(updatedBefore, server.UpdatedAt);
        }

        AgentUpdateRequest? refused;
        await using (var db = NewContext())
        {
            refused = await new AgentUpdateRepository(db, clock).FailWaitingAsync(
                requestId, Target, "scanner-manifest-incompatible", "refused", TestContext.Current.CancellationToken);
        }
        Assert.NotNull(refused);
        Assert.Equal(AgentUpdateRequestStatus.Failed, refused.Status);
        Assert.Equal(serverId, refused.ServerId);
        Assert.NotNull(refused.Server);
        Assert.Equal(failedAt.UtcDateTime, refused.Server.UpdatedAt);

        clock.Advance(TimeSpan.FromHours(1));
        await using (var again = NewContext())
        {
            Assert.Null(await new AgentUpdateRepository(again, clock).FailWaitingAsync(
                requestId, Target, "scanner-manifest-incompatible", "refused", TestContext.Current.CancellationToken));
        }

        await using var verify = NewContext();
        var request = await verify.AgentUpdateRequests.AsNoTracking()
            .SingleAsync(item => item.Id == requestId, TestContext.Current.CancellationToken);
        Assert.False(request.IsActive);
        Assert.Equal(AgentUpdateRequestStatus.Failed, request.Status);
        Assert.Equal("scanner-manifest-incompatible", request.FailureCode);
        Assert.Equal("refused", request.FailureDiagnostic);
        Assert.Null(request.TaskId);
        Assert.Empty(await verify.Tasks.AsNoTracking()
            .Where(item => item.ServerId == serverId && item.Operation == OperationKind.AgentSelfUpdate)
            .ToListAsync(TestContext.Current.CancellationToken));
        var server2 = await verify.Servers.AsNoTracking()
            .SingleAsync(item => item.Id == serverId, TestContext.Current.CancellationToken);
        Assert.False(server2.AgentUpdateReserved);
        Assert.Null(server2.AgentUpdateReservedAt);
        Assert.Equal(failedAt.UtcDateTime, server2.UpdatedAt);
    }

    private static bool IsRequestUpdate(DbCommand command) =>
        command.CommandText.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
        && command.CommandText.Contains("\"AgentUpdateRequests\"", StringComparison.Ordinal);

    private static bool IsRequestSelect(DbCommand command) =>
        command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
        && command.CommandText.Contains("\"AgentUpdateRequests\"", StringComparison.Ordinal);

    /// <summary>A context with a bounded command timeout, so a deadlock fails the test fast instead of hanging.</summary>
    private AppDbContext NewContextWith(CommandHook? hook)
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(ConnectionString, npgsql => npgsql.CommandTimeout((int)StepTimeout.TotalSeconds));
        if (hook is not null)
            builder.AddInterceptors(hook);
        return new AppDbContext(builder.Options);
    }

    /// <summary>Waits for a signal; when the watched task ends first (an exception), surfaces its outcome.</summary>
    private static async Task WaitAsync(SemaphoreSlim signal, string what, Task? watched = null)
    {
        var signalled = signal.WaitAsync(StepTimeout);
        if (watched is not null && ReferenceEquals(await Task.WhenAny(signalled, watched).ConfigureAwait(false), watched))
        {
            await watched.ConfigureAwait(false);
            throw new InvalidOperationException($"The task ended before {what}.");
        }
        if (!await signalled.ConfigureAwait(false))
            throw new TimeoutException($"Timed out after {StepTimeout.TotalSeconds}s waiting for {what}.");
    }

    /// <summary>Proves the blocking is real: PostgreSQL itself reports a backend waiting on a lock while
    /// running an UPDATE of a request.</summary>
    private async Task WaitUntilABackendWaitsOnTheRequestLockAsync()
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        var deadline = DateTime.UtcNow + StepTimeout;
        while (DateTime.UtcNow < deadline)
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                SELECT count(*) FROM pg_stat_activity
                WHERE datname = current_database() AND wait_event_type = 'Lock'
                  AND query LIKE 'UPDATE "AgentUpdateRequests"%';
                """;
            var waiting = Convert.ToInt32(
                await command.ExecuteScalarAsync(TestContext.Current.CancellationToken),
                System.Globalization.CultureInfo.InvariantCulture);
            if (waiting > 0) return;
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        throw new TimeoutException("No PostgreSQL backend waited on a lock for the request row.");
    }

    private async Task<(int RequestId, int ServerId)> ReserveNewRequestAsync()
    {
        await using var db = NewContext();
        var server = new Server
        {
            Name = "agent-race",
            Hostname = "agent-race",
            Organization = new Organization
            {
                Name = "Agent update fail race",
                Slug = $"agent-update-race-{Guid.NewGuid():N}",
                Description = "Agent update fail-waiting race tests"
            },
            Status = ServerStatus.Online,
            AgentVersion = "0.9.0",
            AgentProtocolVersion = AgentProtocol.CurrentVersion,
            AgentCapabilitiesJson = "[\"agent.self-update\",\"shell.execute\"]",
            LastHeartbeat = DateTime.UtcNow
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var reserved = await new AgentUpdateRepository(db, TimeProvider.System).ReserveAsync(
            server,
            new AgentReleaseManifestDto
            {
                SoftwareVersion = Target,
                ProtocolVersion = AgentProtocol.CurrentVersion,
                MinimumSupportedProtocol = AgentProtocol.MinimumSupportedVersion,
                MaximumSupportedProtocol = AgentProtocol.MaximumSupportedVersion,
                SoftwareCapabilities = [AgentCapabilities.SelfUpdate]
            },
            "admin",
            TestContext.Current.CancellationToken);
        return (reserved.Request.Id, server.Id);
    }

    /// <summary>Runs <paramref name="beforeWrite"/> once, right before the context issues its first
    /// UPDATE: after everything the code under test read, before anything it writes.</summary>
    private sealed class BeforeFirstWriteInterceptor(Func<Task> beforeWrite) : DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            await RunOnceBeforeUpdateAsync(command).ConfigureAwait(false);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await RunOnceBeforeUpdateAsync(command).ConfigureAwait(false);
            return result;
        }

        private async Task RunOnceBeforeUpdateAsync(DbCommand command)
        {
            if (Fired || !command.CommandText.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase))
                return;
            Fired = true;
            await beforeWrite().ConfigureAwait(false);
        }
    }

    /// <summary>Counts the commands matching <c>match</c>, runs <see cref="Before"/> once right before and
    /// <see cref="After"/> once right after the first of them, and records the SQLSTATE of every command
    /// PostgreSQL rejected on this context.</summary>
    private sealed class CommandHook(Func<DbCommand, bool> match) : DbCommandInterceptor
    {
        public Func<Task>? Before { get; init; }
        public Func<Task>? After { get; init; }
        public bool BeforeFired { get; private set; }
        public bool AfterFired { get; private set; }
        public int Matches { get; private set; }
        public List<string> FailedSqlStates { get; } = [];

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            await BeforeAsync(command).ConfigureAwait(false);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await BeforeAsync(command).ConfigureAwait(false);
            return result;
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            await AfterAsync(command).ConfigureAwait(false);
            return result;
        }

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            await AfterAsync(command).ConfigureAwait(false);
            return result;
        }

        public override Task CommandFailedAsync(
            DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            if (eventData.Exception is PostgresException postgres)
                FailedSqlStates.Add(postgres.SqlState);
            return Task.CompletedTask;
        }

        private async Task BeforeAsync(DbCommand command)
        {
            if (!match(command)) return;
            Matches++;
            if (BeforeFired || Before is null) return;
            BeforeFired = true;
            await Before().ConfigureAwait(false);
        }

        private async Task AfterAsync(DbCommand command)
        {
            if (!match(command) || AfterFired || After is null) return;
            AfterFired = true;
            await After().ConfigureAwait(false);
        }
    }
}
