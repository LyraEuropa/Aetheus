// SPDX-License-Identifier: EUPL-1.2
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Aetheus.Back.IntegrationTests;

/// <summary>D23-7b: a deployment interrupted during a concurrent index build leaves an invalid index that the retry keeps
/// (IF NOT EXISTS) and no query uses. On a real PostgreSQL, the retry must end with the seven migrations recorded and every
/// index valid.</summary>
public sealed class RebuildInvalidReadIndexesMigrationTests(PostgresFixture fixture) : RelationalTestBase(fixture)
{
    private const string FirstReadIndexMigration = "20261223144501_VulnerabilityAffectedPackageAdvisoryEcosystemIndex";
    private const string LastReadIndexMigration = "20261223144507_RebuildInvalidReadIndexes";
    private const string Interrupted = "IX_AppMetricSamples_MonitoredAppId_Timestamp";
    private static readonly string[] Missing = ["IX_AnalysisMetrics_OrganizationId_ProjectId", "IX_TaskLogs_TaskId_Level_Lines"];
    private static readonly string[] Built =
    [
        "IX_PipelineRuns_PipelineId_StartedAt_PublicAddress", "IX_VulnerabilityAdvisories_Id_Severity",
        "IX_VulnerabilityAffectedPackages_AdvisoryId_Ecosystem_Pattern"
    ];

    [Fact]
    public async Task ARetryAfterAnInterruptedBuild_LeavesEveryIndexValid_AndRebuildsOnlyTheInvalidOne()
    {
        var ct = TestContext.Current.CancellationToken;
        await ResetAndMigrateAsync();
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        await using (var forget = new NpgsqlCommand(
            """
            DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" BETWEEN @first AND @last;
            DROP INDEX "IX_AnalysisMetrics_OrganizationId_ProjectId", "IX_TaskLogs_TaskId_Level_Lines", "IX_AppMetricSamples_MonitoredAppId_Timestamp";
            """, connection))
        {
            forget.Parameters.AddWithValue("first", FirstReadIndexMigration);
            forget.Parameters.AddWithValue("last", LastReadIndexMigration);
            await forget.ExecuteNonQueryAsync(ct);
        }
        await InterruptTheBuildAsync(connection, ct);
        var before = await ReadIndexesAsync(connection, ct);
        Assert.Equal([Interrupted], before.Where(index => !index.Value.Valid).Select(index => index.Key));
        Assert.Equal(Built.Append(Interrupted).Order(StringComparer.Ordinal), before.Keys.Order(StringComparer.Ordinal));

        await using (var db = NewContext())
        {
            Assert.Equal(7, (await db.Database.GetPendingMigrationsAsync(ct)).Count());
            await db.Database.MigrateAsync(ct);
            Assert.Empty(await db.Database.GetPendingMigrationsAsync(ct));
            Assert.Equal(7, (await db.Database.GetAppliedMigrationsAsync(ct)).Count(id =>
                string.CompareOrdinal(id, FirstReadIndexMigration) >= 0 && string.CompareOrdinal(id, LastReadIndexMigration) <= 0));
        }

        var after = await ReadIndexesAsync(connection, ct);
        Assert.Equal(Built.Concat(Missing).Append(Interrupted).Order(StringComparer.Ordinal), after.Keys.Order(StringComparer.Ordinal));
        Assert.All(after.Values, index => Assert.True(index.Valid));
        // A rebuild writes a new file and blocks the writes of the table: the indexes already valid keep theirs.
        Assert.All(Built, name => Assert.Equal(before[name].File, after[name].File));
    }

    /// <summary>A real interrupted build: CONCURRENTLY records the index first, then waits for the transactions that write to
    /// the table, and the statement timeout ends it there.</summary>
    private async Task InterruptTheBuildAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var writer = new NpgsqlConnection(ConnectionString);
        await writer.OpenAsync(ct);
        await using var transaction = await writer.BeginTransactionAsync(ct);
        await using (var write = new NpgsqlCommand("LOCK TABLE \"AppMetricSamples\" IN ROW EXCLUSIVE MODE", writer, transaction))
            await write.ExecuteNonQueryAsync(ct);

        await using (var limit = new NpgsqlCommand("SET statement_timeout = '2s'", connection)) await limit.ExecuteNonQueryAsync(ct);
        await using (var build = new NpgsqlCommand(
            "CREATE INDEX CONCURRENTLY \"IX_AppMetricSamples_MonitoredAppId_Timestamp\" ON \"AppMetricSamples\" (\"MonitoredAppId\", \"Timestamp\")", connection))
        {
            var interruption = await Assert.ThrowsAsync<PostgresException>(() => build.ExecuteNonQueryAsync(ct));
            Assert.Equal(PostgresErrorCodes.QueryCanceled, interruption.SqlState);
        }
        await using (var reset = new NpgsqlCommand("RESET statement_timeout", connection)) await reset.ExecuteNonQueryAsync(ct);
        await transaction.RollbackAsync(ct);
    }

    private static async Task<Dictionary<string, (bool Valid, uint File)>> ReadIndexesAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var read = new NpgsqlCommand(
            """
            SELECT index_class.relname::text, pg_index.indisvalid, pg_relation_filenode(index_class.oid)
            FROM pg_index JOIN pg_class AS index_class ON index_class.oid = pg_index.indexrelid
            WHERE index_class.relname = ANY(@names)
            """, connection);
        read.Parameters.AddWithValue("names", Built.Concat(Missing).Append(Interrupted).ToArray());
        await using var reader = await read.ExecuteReaderAsync(ct);
        var indexes = new Dictionary<string, (bool Valid, uint File)>();
        while (await reader.ReadAsync(ct)) indexes.Add(reader.GetString(0), (reader.GetBoolean(1), reader.GetFieldValue<uint>(2)));
        return indexes;
    }
}
