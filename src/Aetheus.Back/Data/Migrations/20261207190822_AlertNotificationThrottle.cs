using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aetheus.Back.Data.Migrations;

/// <inheritdoc />
public partial class AlertNotificationThrottle : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "NotifiedAt",
            table: "AlertOccurrences",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Subject",
            table: "AlertOccurrences",
            type: "character varying(200)",
            maxLength: 200,
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_AlertOccurrences_ServerId_RuleName_Metric_NotifiedAt",
            table: "AlertOccurrences",
            columns: new[] { "ServerId", "RuleName", "Metric", "NotifiedAt" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_AlertOccurrences_ServerId_RuleName_Metric_NotifiedAt",
            table: "AlertOccurrences");

        migrationBuilder.DropColumn(
            name: "NotifiedAt",
            table: "AlertOccurrences");

        migrationBuilder.DropColumn(
            name: "Subject",
            table: "AlertOccurrences");
    }
}
