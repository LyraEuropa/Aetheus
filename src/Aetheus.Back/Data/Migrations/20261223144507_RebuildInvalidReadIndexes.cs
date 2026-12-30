using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aetheus.Back.Data.Migrations;

/// <inheritdoc />
public partial class RebuildInvalidReadIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // The six previous migrations build their index CONCURRENTLY with IF NOT EXISTS. When one was interrupted (host
        // restart, timeout), its retry kept the invalid index it had left, which no query uses. Nothing to do otherwise.
        // The rebuild blocks the writes of that one table for its length: the price of an interrupted deployment only.
        // AETHEUS_EXPAND_CONTRACT_SQL_REVIEWED: rebuilds only an invalid leftover of these very indexes, changes no data and no schema.
        migrationBuilder.Sql(@"
DO $$
DECLARE leftover text;
BEGIN
    FOR leftover IN
        SELECT index_class.relname
        FROM pg_index
        JOIN pg_class AS index_class ON index_class.oid = pg_index.indexrelid
        WHERE NOT pg_index.indisvalid
            AND index_class.relname IN (
                'IX_VulnerabilityAffectedPackages_AdvisoryId_Ecosystem_Pattern',
                'IX_VulnerabilityAdvisories_Id_Severity',
                'IX_PipelineRuns_PipelineId_StartedAt_PublicAddress',
                'IX_AnalysisMetrics_OrganizationId_ProjectId',
                'IX_AppMetricSamples_MonitoredAppId_Timestamp',
                'IX_TaskLogs_TaskId_Level_Lines')
    LOOP
        EXECUTE format('REINDEX INDEX %I', leftover);
    END LOOP;
END $$;");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Nothing to undo: the indexes belong to the migrations that create them.
    }
}
