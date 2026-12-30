using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aetheus.Back.Data.Migrations;

/// <inheritdoc />
public partial class AddProjectSourceRepository : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "SourceRepositoryId",
            table: "Projects",
            type: "integer",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_Projects_SourceRepositoryId",
            table: "Projects",
            column: "SourceRepositoryId");

        migrationBuilder.AddForeignKey(
            name: "FK_Projects_GitInternalRepos_SourceRepositoryId",
            table: "Projects",
            column: "SourceRepositoryId",
            principalTable: "GitInternalRepos",
            principalColumn: "Id",
            onDelete: ReferentialAction.SetNull);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_Projects_GitInternalRepos_SourceRepositoryId",
            table: "Projects");

        migrationBuilder.DropIndex(
            name: "IX_Projects_SourceRepositoryId",
            table: "Projects");

        migrationBuilder.DropColumn(
            name: "SourceRepositoryId",
            table: "Projects");
    }
}
