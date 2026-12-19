using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aetheus.Back.Data.Migrations;

/// <inheritdoc />
public partial class AddAnalysisFindingOccurrenceNewIndex : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_AnalysisFindingOccurrences_New_ReportId_FindingId",
            table: "AnalysisFindingOccurrences",
            columns: new[] { "AnalysisReportId", "AnalysisFindingId" },
            filter: "\"IsNew\"");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_AnalysisFindingOccurrences_New_ReportId_FindingId",
            table: "AnalysisFindingOccurrences");
    }
}
