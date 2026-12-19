using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aetheus.Back.Data.Migrations;

/// <inheritdoc />
public partial class AddPreRebootSystemUpdate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "UpdateAtUtc",
            table: "ServerRebootSchedules",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "UpdateDetail",
            table: "ServerRebootSchedules",
            type: "character varying(2000)",
            maxLength: 2000,
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "UpdateExitCode",
            table: "ServerRebootSchedules",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "UpdateOccurrenceUtc",
            table: "ServerRebootSchedules",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "UpdateOutcome",
            table: "ServerRebootSchedules",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<int>(
            name: "UpdatePackageCount",
            table: "ServerRebootSchedules",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "UpdateRebootRequired",
            table: "ServerRebootSchedules",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<int>(
            name: "UpdateTaskId",
            table: "ServerRebootSchedules",
            type: "integer",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "UpdateAtUtc",
            table: "ServerRebootSchedules");

        migrationBuilder.DropColumn(
            name: "UpdateDetail",
            table: "ServerRebootSchedules");

        migrationBuilder.DropColumn(
            name: "UpdateExitCode",
            table: "ServerRebootSchedules");

        migrationBuilder.DropColumn(
            name: "UpdateOccurrenceUtc",
            table: "ServerRebootSchedules");

        migrationBuilder.DropColumn(
            name: "UpdateOutcome",
            table: "ServerRebootSchedules");

        migrationBuilder.DropColumn(
            name: "UpdatePackageCount",
            table: "ServerRebootSchedules");

        migrationBuilder.DropColumn(
            name: "UpdateRebootRequired",
            table: "ServerRebootSchedules");

        migrationBuilder.DropColumn(
            name: "UpdateTaskId",
            table: "ServerRebootSchedules");
    }
}
