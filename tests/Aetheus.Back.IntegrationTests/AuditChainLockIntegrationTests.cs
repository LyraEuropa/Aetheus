// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// The lock of the audit chain on real PostgreSQL. Each <see cref="Writer"/> has its own context and connection and
/// shares no in-process state with the others, so several of them stand for several instances of the backend.
/// </summary>
public sealed class AuditChainLockIntegrationTests(PostgresFixture fixture) : RelationalTestBase(fixture)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ManyWriters_WithAndWithoutATransaction_KeepOneChain()
    {
        await ResetAndMigrateAsync();

        await Task.WhenAll(Enumerable.Range(0, 12).Select(async number =>
        {
            await using var writer = new Writer(NewContext());
            for (var turn = 0; turn < 8; turn++)
            {
                if (number % 2 == 0)
                    await writer.LogAsync($"w{number}.{turn}");
                else
                    await writer.Scope.ExecuteInTransactionAsync(async () =>
                    {
                        await writer.LogAsync($"w{number}.{turn}.a");
                        await writer.LogAsync($"w{number}.{turn}.b");
                    }, Ct);
            }
        })).WaitAsync(Patience, Ct);

        await AssertChainAsync((6 * 8) + (6 * 8 * 2));
    }

    [Fact]
    public async Task OpenTransaction_WithAnEntry_HoldsNobody_AndCannotDeadlockOnItsNextRow()
    {
        await ResetAndMigrateAsync();
        await using (var seed = NewContext())
        {
            seed.Organizations.AddRange(
                new Organization { Name = "One", Slug = "chain-one" }, new Organization { Name = "Two", Slug = "chain-two" });
            await seed.SaveChangesAsync(Ct);
        }

        await using var first = new Writer(NewContext());
        await using var second = new Writer(NewContext());
        await using var third = new Writer(NewContext());

        await first.Scope.BeginTransactionAsync(Ct);
        await first.DescribeAsync("chain-one");
        await first.LogAsync("first");

        // The first transaction is still open: an ordinary audited action goes through.
        await third.LogAsync("third").WaitAsync(Patience, Ct);

        // The second holds the row the first will write next, and audits: the chain held by one and the row by the
        // other was the deadlock.
        await second.Scope.BeginTransactionAsync(Ct);
        await second.DescribeAsync("chain-two");
        var next = first.DescribeAsync("chain-two");
        await second.LogAsync("second").WaitAsync(Patience, Ct);
        await second.Scope.CommitAsync(Ct).WaitAsync(Patience, Ct);
        await next.WaitAsync(Patience, Ct);
        await first.Scope.CommitAsync(Ct).WaitAsync(Patience, Ct);

        Assert.Equal(["third", "second", "first"], await AssertChainAsync(3));
    }

    [Fact]
    public async Task RolledBackTransaction_LeavesNoEntry_AndTheChainGoesOn()
    {
        await ResetAndMigrateAsync();
        await using var writer = new Writer(NewContext());
        await writer.LogAsync("before");

        await writer.Scope.BeginTransactionAsync(Ct);
        await writer.LogAsync("abandoned");
        await writer.Scope.RollbackAsync(Ct);

        // Opened without the scope: the entry is written at once, in that transaction.
        await using (var transaction = await writer.Db.Database.BeginTransactionAsync(Ct))
        {
            await writer.LogAsync("abandoned too");
            await transaction.RollbackAsync(Ct);
        }

        await writer.LogAsync("after");

        Assert.Equal(["before", "after"], await AssertChainAsync(2));
    }

    [Fact]
    public async Task WriterOfThePreviousVersion_WithoutTheLock_MakesTheEntryRetryOnItsHead()
    {
        await ResetAndMigrateAsync();
        await using var writer = new Writer(NewContext());
        await writer.LogAsync("shared head");

        await using var older = NewContext();
        var olderRepository = new AuditRepository(older);
        await using var open = await older.Database.BeginTransactionAsync(Ct);
        var entry = new AuditLog
        {
            Username = "system",
            Action = "older",
            EntityType = "Test",
            Timestamp = new DateTime(2026, 12, 28, 0, 0, 0, DateTimeKind.Utc),
            PreviousHash = await olderRepository.GetLastHashAsync(Ct),
        };
        entry.Hash = new AuditChainService(olderRepository).ComputeHash(entry, entry.PreviousHash);
        await olderRepository.AddAsync(entry, Ct);

        var waiting = writer.LogAsync("newer");
        await WaitForABlockedInsertAsync();
        await open.CommitAsync(Ct);
        await waiting.WaitAsync(Patience, Ct);

        Assert.Equal(["shared head", "older", "newer"], await AssertChainAsync(3));
    }

    [Fact]
    public async Task EntryThatCannotBeWritten_UndoesTheUnsavedChangesSavedWithIt()
    {
        await ResetAndMigrateAsync();
        await using var writer = new Writer(NewContext());
        writer.Db.Organizations.Add(new Organization { Name = "Unsaved", Slug = "chain-unsaved" });

        // PostgreSQL refuses a NUL character in a text.
        await Assert.ThrowsAsync<DbUpdateException>(() => writer.LogAsync("refused\0"));

        Assert.Empty(writer.Db.ChangeTracker.Entries());
        await using var read = NewContext();
        Assert.False(await read.Organizations.AnyAsync(organization => organization.Slug == "chain-unsaved", Ct));
        await AssertChainAsync(0);
    }

    private async Task WaitForABlockedInsertAsync()
    {
        await using var probe = NewContext();
        var until = DateTime.UtcNow + Patience;
        while (await probe.Database.SqlQueryRaw<int>(
            "SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'").SingleAsync(Ct) == 0)
        {
            Assert.True(DateTime.UtcNow < until, "The second writer never waited for the open one.");
            await Task.Delay(20, Ct);
        }
    }

    /// <summary>Verifies every hash and link, and returns the actions in chain order.</summary>
    private async Task<List<string>> AssertChainAsync(int entries)
    {
        await using var read = NewContext();
        var chain = await new AuditChainService(new AuditRepository(read)).VerifyChainAsync(Ct);
        Assert.True(chain.IsValid, chain.ErrorMessage);
        Assert.Equal(entries, chain.TotalEntries);
        return await read.AuditLogs.OrderBy(entry => entry.Id).Select(entry => entry.Action).ToListAsync(Ct);
    }

    private sealed class Writer : IAsyncDisposable
    {
        private readonly AuditService _audit;

        public Writer(AppDbContext db)
        {
            Db = db;
            Scope = new DbTransactionScope(db);
            var repository = new AuditRepository(db);
            _audit = new AuditService(repository, new HttpContextAccessor(), new AuditChainService(repository),
                new MemoryCache(new MemoryCacheOptions()), TimeProvider.System, transaction: Scope);
        }

        public AppDbContext Db { get; }

        public DbTransactionScope Scope { get; }

        public Task LogAsync(string action) => _audit.LogAsync(action, "Test", ct: Ct);

        public async Task DescribeAsync(string slug)
        {
            var organization = await Db.Organizations.SingleAsync(candidate => candidate.Slug == slug, Ct);
            organization.Description = Guid.NewGuid().ToString();
            await Db.SaveChangesAsync(Ct);
        }

        public async ValueTask DisposeAsync()
        {
            await Scope.DisposeAsync();
            await Db.DisposeAsync();
        }
    }
}
