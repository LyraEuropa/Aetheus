using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aetheus.Back.Data.Migrations;

/// <inheritdoc />
public partial class AnalysisMetricOrganizationProjectIndex : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // CONCURRENTLY: the colour still serving keeps writing to the table during the build. It cannot run inside a
        // transaction, so it is alone in its migration. An interrupted build leaves an invalid index under this name, which
        // IF NOT EXISTS keeps on the next attempt: RebuildInvalidReadIndexes, applied last, rebuilds it.
        // AETHEUS_EXPAND_CONTRACT_SQL_REVIEWED: additive index, the analysis metrics of each project, for the storage budget, built without blocking writes.
        migrationBuilder.Sql(@"CREATE INDEX CONCURRENTLY IF NOT EXISTS ""IX_AnalysisMetrics_OrganizationId_ProjectId"" ON ""AnalysisMetrics"" (""OrganizationId"", ""ProjectId"");", suppressTransaction: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_AnalysisMetrics_OrganizationId_ProjectId",
            table: "AnalysisMetrics");
    }
}
