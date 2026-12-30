using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aetheus.Back.Data.Migrations;

/// <inheritdoc />
public partial class AddProjectNuGetPackage : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "NuGetPackageId",
            table: "Projects",
            type: "character varying(100)",
            maxLength: 100,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "NuGetVersion",
            table: "Projects",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "NuGetVersionCheckedAt",
            table: "Projects",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "NuGetVersionState",
            table: "Projects",
            type: "integer",
            nullable: false,
            defaultValue: 0);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "NuGetPackageId",
            table: "Projects");

        migrationBuilder.DropColumn(
            name: "NuGetVersion",
            table: "Projects");

        migrationBuilder.DropColumn(
            name: "NuGetVersionCheckedAt",
            table: "Projects");

        migrationBuilder.DropColumn(
            name: "NuGetVersionState",
            table: "Projects");
    }
}
