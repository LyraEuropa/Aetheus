using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aetheus.Back.Data.Migrations;

/// <inheritdoc />
public partial class AddServerMaxConcurrentPipelineRuns : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "MaxConcurrentPipelineRuns",
            table: "Servers",
            type: "integer",
            nullable: false,
            // D21-27: every existing server runs one pipeline run at a time, the default of a new one.
            defaultValue: 1);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "MaxConcurrentPipelineRuns",
            table: "Servers");
    }
}
