using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aetheus.Back.Data.Migrations;

/// <inheritdoc />
public partial class UnlimitedGradeSnapshot : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // AETHEUS_EXPAND_CONTRACT_SQL_REVIEWED: removes a varchar bound only (100000 -> none). Everything V-1 writes still
        // fits, and V-1 reads a longer value as any other text. PostgreSQL changes the type in its catalog without rewriting
        // the table or an index: the ACCESS EXCLUSIVE lock lasts for that alone. Nothing is dropped. Written as raw SQL
        // because the gate refuses EF's AlterColumn, which cannot tell this widening from a breaking change.
        migrationBuilder.Sql("ALTER TABLE \"AnalysisEvaluations\" ALTER COLUMN \"GradeSnapshotJson\" TYPE text;");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<string>(
            name: "GradeSnapshotJson",
            table: "AnalysisEvaluations",
            type: "character varying(100000)",
            maxLength: 100000,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "text");
    }
}
