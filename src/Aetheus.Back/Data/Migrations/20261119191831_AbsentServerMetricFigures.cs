using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aetheus.Back.Data.Migrations
{
    /// <inheritdoc />
    public partial class AbsentServerMetricFigures : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // AETHEUS_EXPAND_CONTRACT_SQL_REVIEWED: DROP NOT NULL widens the accepted rows without touching existing
            // data, keys or indexes, so every insert of the previous release (V-1, which always writes the five
            // figures) still succeeds. V-1 maps these columns as plain doubles: it can read a NULL row only if one was
            // written by this release, that is by an agent that could not read a figure (recette R-21). After a
            // rollback to V-1 its latest-metric, alert-window and daily-recap reads fail on those rare rows until
            // retention deletes them; the rollback stays binary-only and the rows are purged with
            // DELETE FROM "ServerMetrics" WHERE "CpuPercent" IS NULL OR "MemoryTotalMb" IS NULL OR "DiskTotalGb" IS NULL.
            migrationBuilder.Sql(
                "ALTER TABLE \"ServerMetrics\" ALTER COLUMN \"CpuPercent\" DROP NOT NULL, "
                + "ALTER COLUMN \"MemoryUsedMb\" DROP NOT NULL, ALTER COLUMN \"MemoryTotalMb\" DROP NOT NULL, "
                + "ALTER COLUMN \"DiskUsedGb\" DROP NOT NULL, ALTER COLUMN \"DiskTotalGb\" DROP NOT NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<double>(
                name: "MemoryUsedMb",
                table: "ServerMetrics",
                type: "double precision",
                nullable: false,
                defaultValue: 0.0,
                oldClrType: typeof(double),
                oldType: "double precision",
                oldNullable: true);

            migrationBuilder.AlterColumn<double>(
                name: "MemoryTotalMb",
                table: "ServerMetrics",
                type: "double precision",
                nullable: false,
                defaultValue: 0.0,
                oldClrType: typeof(double),
                oldType: "double precision",
                oldNullable: true);

            migrationBuilder.AlterColumn<double>(
                name: "DiskUsedGb",
                table: "ServerMetrics",
                type: "double precision",
                nullable: false,
                defaultValue: 0.0,
                oldClrType: typeof(double),
                oldType: "double precision",
                oldNullable: true);

            migrationBuilder.AlterColumn<double>(
                name: "DiskTotalGb",
                table: "ServerMetrics",
                type: "double precision",
                nullable: false,
                defaultValue: 0.0,
                oldClrType: typeof(double),
                oldType: "double precision",
                oldNullable: true);

            migrationBuilder.AlterColumn<double>(
                name: "CpuPercent",
                table: "ServerMetrics",
                type: "double precision",
                nullable: false,
                defaultValue: 0.0,
                oldClrType: typeof(double),
                oldType: "double precision",
                oldNullable: true);
        }
    }
}
