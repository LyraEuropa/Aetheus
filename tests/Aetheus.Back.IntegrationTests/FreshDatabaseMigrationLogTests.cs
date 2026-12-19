// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// Zero-warning rule: applying every migration to an empty PostgreSQL database logs no warning (or worse) in the
/// <c>Microsoft.EntityFrameworkCore.Migrations</c> category, with the options the host and the migration bundle use
/// (<see cref="MigrationWarningConfiguration"/>). Without them the three shipped <c>CONCURRENTLY</c> index migrations log
/// <c>Migrations[20410]</c>; the category itself is never filtered.
/// </summary>
public sealed class FreshDatabaseMigrationLogTests(SharedPostgresContainer shared)
{
    [Fact]
    public async Task MigratingAnEmptyDatabase_LogsNoMigrationsWarning()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionString = shared.DatabaseConnectionString($"aetheus_it_freshlog_{Guid.NewGuid():N}");
        await PostgresDatabaseTemplate.CreateEmptyAsync(connectionString);
        try
        {
            var provider = new CapturingLoggerProvider();
            using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(provider).SetMinimumLevel(LogLevel.Warning));
            var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).UseLoggerFactory(loggerFactory);
            options.IgnoreShippedNonTransactionalMigrationWarning();
            await using (var db = new AppDbContext(options.Options))
            {
                await db.Database.MigrateAsync(ct);
            }

            var offending = provider.Entries
                .Select(entry => $"Migrations[{entry.EventId.Id}] {entry.Message}")
                .ToList();
            Assert.True(offending.Count == 0, "Migrations warnings on a fresh database:" + Environment.NewLine + string.Join(Environment.NewLine, offending));
        }
        finally
        {
            await PostgresDatabaseTemplate.DropAsync(connectionString);
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly List<(EventId EventId, string Message)> _entries = [];

        public IReadOnlyList<(EventId EventId, string Message)> Entries
        {
            get { lock (_entries) { return [.. _entries]; } }
        }

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _entries);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(string category, List<(EventId, string)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (!category.StartsWith("Microsoft.EntityFrameworkCore.Migrations", StringComparison.Ordinal))
                    return;
                lock (entries)
                    entries.Add((eventId, formatter(state, exception)));
            }
        }
    }
}
