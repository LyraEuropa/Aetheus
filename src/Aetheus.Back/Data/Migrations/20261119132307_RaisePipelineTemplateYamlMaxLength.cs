using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aetheus.Back.Data.Migrations
{
    /// <inheritdoc />
    public partial class RaisePipelineTemplateYamlMaxLength : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // AETHEUS_EXPAND_CONTRACT_SQL_REVIEWED: widens a varchar bound only (50000 -> 200000); every value V-1
            // writes still fits, PostgreSQL changes the type without rewriting the table, nothing is dropped.
            migrationBuilder.Sql(
                "ALTER TABLE \"PipelineTemplateVersions\" ALTER COLUMN \"YamlContent\" TYPE character varying(200000);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "YamlContent",
                table: "PipelineTemplateVersions",
                type: "character varying(50000)",
                maxLength: 50000,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(200000)",
                oldMaxLength: 200000);
        }
    }
}
