using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aetheus.Back.Data.Migrations;

/// <inheritdoc />
public partial class ReleaseRetiredServerHostnames : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_Servers_Hostname_Active",
            table: "Servers",
            column: "Hostname",
            unique: true,
            filter: "\"DeletedAt\" IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Servers_Name_Active",
            table: "Servers",
            column: "Name",
            unique: true,
            filter: "\"DeletedAt\" IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Servers_OrganizationId_Hostname",
            table: "Servers",
            columns: new[] { "OrganizationId", "Hostname" },
            unique: true);

        // AETHEUS_EXPAND_CONTRACT_SQL_REVIEWED: INST-27, the hostname and the name of a retired server no longer block another
        // organization. The two site-wide unique indexes are relaxed to the active servers, by the indexes created above, which
        // cannot fail: every existing value is unique already. Safe for the version still running during a blue-green cutover:
        // it looks for a hostname in every organization, retired servers included, before it writes, which is stricter. No data
        // is removed. Raw SQL with IF EXISTS so a re-run cannot fail the deploy. Rolling back fails once a retired server
        // shares its hostname or its name with another server: purge or rename that one first.
        migrationBuilder.Sql("DROP INDEX IF EXISTS \"IX_Servers_Hostname\";");
        // AETHEUS_EXPAND_CONTRACT_SQL_REVIEWED: the name follows the hostname, for the same reasons.
        migrationBuilder.Sql("DROP INDEX IF EXISTS \"IX_Servers_Name\";");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Servers_Hostname_Active",
            table: "Servers");

        migrationBuilder.DropIndex(
            name: "IX_Servers_Name_Active",
            table: "Servers");

        migrationBuilder.DropIndex(
            name: "IX_Servers_OrganizationId_Hostname",
            table: "Servers");

        migrationBuilder.CreateIndex(
            name: "IX_Servers_Hostname",
            table: "Servers",
            column: "Hostname",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Servers_Name",
            table: "Servers",
            column: "Name",
            unique: true);
    }
}
