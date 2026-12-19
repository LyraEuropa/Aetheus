using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aetheus.Back.Data.Migrations;

/// <inheritdoc />
public partial class AddAnalysisFindingResolutionReason : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "Resolution",
            table: "AnalysisFindings",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "ResolvedByPipelineRunId",
            table: "AnalysisFindings",
            type: "integer",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_AnalysisFindings_ResolvedByPipelineRunId",
            table: "AnalysisFindings",
            column: "ResolvedByPipelineRunId");

        migrationBuilder.AddForeignKey(
            name: "FK_AnalysisFindings_PipelineRuns_ResolvedByPipelineRunId",
            table: "AnalysisFindings",
            column: "ResolvedByPipelineRunId",
            principalTable: "PipelineRuns",
            principalColumn: "Id",
            onDelete: ReferentialAction.SetNull);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_AnalysisFindings_PipelineRuns_ResolvedByPipelineRunId",
            table: "AnalysisFindings");

        migrationBuilder.DropIndex(
            name: "IX_AnalysisFindings_ResolvedByPipelineRunId",
            table: "AnalysisFindings");

        migrationBuilder.DropColumn(
            name: "Resolution",
            table: "AnalysisFindings");

        migrationBuilder.DropColumn(
            name: "ResolvedByPipelineRunId",
            table: "AnalysisFindings");
    }
}
