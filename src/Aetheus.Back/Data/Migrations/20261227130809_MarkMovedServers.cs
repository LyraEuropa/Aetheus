using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aetheus.Back.Data.Migrations;

/// <inheritdoc />
public partial class MarkMovedServers : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "MovedAway",
            table: "Servers",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateIndex(
            name: "IX_Servers_OrganizationId_Hostname_Machine",
            table: "Servers",
            columns: new[] { "OrganizationId", "Hostname" },
            unique: true,
            filter: "NOT \"MovedAway\"");

        // AETHEUS_EXPAND_CONTRACT_SQL_REVIEWED: ORG25-3, the row a moved server leaves behind no longer holds its hostname in the
        // organization. The unique index is relaxed to the other rows by the one created above, which cannot fail: no row is
        // marked yet. Safe for the version still running during a blue-green cutover: it never marks a row, so both indexes say
        // the same to it. No data is removed. Raw SQL with IF EXISTS so a re-run cannot fail the deploy. Rolling back fails once
        // a server moved and came back: permanently delete the row it left first.
        migrationBuilder.Sql("DROP INDEX IF EXISTS \"IX_Servers_OrganizationId_Hostname\";");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Servers_OrganizationId_Hostname_Machine",
            table: "Servers");

        migrationBuilder.DropColumn(
            name: "MovedAway",
            table: "Servers");

        migrationBuilder.CreateIndex(
            name: "IX_Servers_OrganizationId_Hostname",
            table: "Servers",
            columns: new[] { "OrganizationId", "Hostname" },
            unique: true);
    }
}
