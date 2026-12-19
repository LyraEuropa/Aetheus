using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aetheus.Back.Data.Migrations;

/// <inheritdoc />
public partial class AddRebootWindowHoldAndAgentRestartReplay : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "AgentRestartReplayedAt",
            table: "PipelineStepRuns",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "ReplayOnAgentRestart",
            table: "PipelineStepRuns",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<DateTime>(
            name: "HeldUntilUtc",
            table: "PipelineRuns",
            type: "timestamp with time zone",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "AgentRestartReplayedAt",
            table: "PipelineStepRuns");

        migrationBuilder.DropColumn(
            name: "ReplayOnAgentRestart",
            table: "PipelineStepRuns");

        migrationBuilder.DropColumn(
            name: "HeldUntilUtc",
            table: "PipelineRuns");
    }
}
