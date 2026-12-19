using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aetheus.Back.Data.Migrations;

/// <inheritdoc />
public partial class AnalysisRetentionDetailIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // On PostgreSQL both indexes are built CONCURRENTLY so the colour still serving keeps writing (a plain
        // CREATE INDEX blocks writes for the whole build; AnalysisMetrics is the hot, large ingest table).
        // CONCURRENTLY cannot run inside a transaction, hence suppressTransaction: true. Every statement is
        // idempotent, so an interrupted apply (the history row is written only at the end) is retried from the
        // start without a "relation already exists": an interrupted build leaves an INVALID index carrying the
        // name, which "IF NOT EXISTS" alone would keep forever, so the leftover is dropped first (no-op on a
        // clean first apply).
        if (migrationBuilder.ActiveProvider?.Contains("Npgsql", System.StringComparison.OrdinalIgnoreCase) == true)
        {
            // AETHEUS_EXPAND_CONTRACT_SQL_REVIEWED: additive; only removes an invalid leftover of this very index before it is rebuilt.
            migrationBuilder.Sql(@"DROP INDEX CONCURRENTLY IF EXISTS ""IX_AnalysisReports_ProjectId_ScannerKey_CreatedAt_Id"";", suppressTransaction: true);
            // AETHEUS_EXPAND_CONTRACT_SQL_REVIEWED: additive index for the "newest report of its project and scanner" probe, built without blocking writes.
            migrationBuilder.Sql(@"CREATE INDEX CONCURRENTLY IF NOT EXISTS ""IX_AnalysisReports_ProjectId_ScannerKey_CreatedAt_Id"" ON ""AnalysisReports"" (""ProjectId"", ""ScannerKey"", ""CreatedAt"", ""Id"");", suppressTransaction: true);
            // AETHEUS_EXPAND_CONTRACT_SQL_REVIEWED: additive; only removes an invalid leftover of this very index before it is rebuilt.
            migrationBuilder.Sql(@"DROP INDEX CONCURRENTLY IF EXISTS ""IX_AnalysisMetrics_AnalysisReportId_Detail"";", suppressTransaction: true);
            // AETHEUS_EXPAND_CONTRACT_SQL_REVIEWED: additive partial index, built without blocking writes; the predicate is the one of the retention query.
            migrationBuilder.Sql(@"CREATE INDEX CONCURRENTLY IF NOT EXISTS ""IX_AnalysisMetrics_AnalysisReportId_Detail"" ON ""AnalysisMetrics"" (""AnalysisReportId"") WHERE ""FilePath"" IS NOT NULL OR ""Symbol"" IS NOT NULL;", suppressTransaction: true);
            return;
        }

        // Non-Npgsql providers (none in production; kept for provider-agnostic tooling) use the standard path.
        migrationBuilder.CreateIndex(
            name: "IX_AnalysisReports_ProjectId_ScannerKey_CreatedAt_Id",
            table: "AnalysisReports",
            columns: new[] { "ProjectId", "ScannerKey", "CreatedAt", "Id" });

        migrationBuilder.CreateIndex(
            name: "IX_AnalysisMetrics_AnalysisReportId_Detail",
            table: "AnalysisMetrics",
            column: "AnalysisReportId",
            filter: "\"FilePath\" IS NOT NULL OR \"Symbol\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_AnalysisReports_ProjectId_ScannerKey_CreatedAt_Id",
            table: "AnalysisReports");

        migrationBuilder.DropIndex(
            name: "IX_AnalysisMetrics_AnalysisReportId_Detail",
            table: "AnalysisMetrics");
    }
}
