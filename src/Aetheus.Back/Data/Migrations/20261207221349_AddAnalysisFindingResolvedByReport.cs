using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aetheus.Back.Data.Migrations;

/// <inheritdoc />
public partial class AddAnalysisFindingResolvedByReport : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "ResolvedByAnalysisReportId",
            table: "AnalysisFindings",
            type: "integer",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_AnalysisFindings_ResolvedByAnalysisReportId",
            table: "AnalysisFindings",
            column: "ResolvedByAnalysisReportId");

        migrationBuilder.AddForeignKey(
            name: "FK_AnalysisFindings_AnalysisReports_ResolvedByAnalysisReportId",
            table: "AnalysisFindings",
            column: "ResolvedByAnalysisReportId",
            principalTable: "AnalysisReports",
            principalColumn: "Id",
            onDelete: ReferentialAction.SetNull);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_AnalysisFindings_AnalysisReports_ResolvedByAnalysisReportId",
            table: "AnalysisFindings");

        migrationBuilder.DropIndex(
            name: "IX_AnalysisFindings_ResolvedByAnalysisReportId",
            table: "AnalysisFindings");

        migrationBuilder.DropColumn(
            name: "ResolvedByAnalysisReportId",
            table: "AnalysisFindings");
    }
}
