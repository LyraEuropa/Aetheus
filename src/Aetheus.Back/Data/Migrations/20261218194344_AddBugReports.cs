using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Aetheus.Back.Data.Migrations;

/// <inheritdoc />
public partial class AddBugReports : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "BugReportKeys",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                ProjectId = table.Column<int>(type: "integer", nullable: false),
                Name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                KeyHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                KeyPrefix = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                CreatedBy = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                LastUsedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                RevokedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BugReportKeys", x => x.Id);
                table.ForeignKey(
                    name: "FK_BugReportKeys_Projects_ProjectId",
                    column: x => x.ProjectId,
                    principalTable: "Projects",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "BugReports",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                ProjectId = table.Column<int>(type: "integer", nullable: false),
                ReportId = table.Column<Guid>(type: "uuid", nullable: false),
                ReportedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                AppName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                AppVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Environment = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                UserName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                UserRolesJson = table.Column<string>(type: "text", nullable: false),
                PageUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                PageTitle = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                Description = table.Column<string>(type: "text", nullable: false),
                VoiceTranscript = table.Column<string>(type: "text", nullable: true),
                JsStateJson = table.Column<string>(type: "text", nullable: false),
                DotnetStateJson = table.Column<string>(type: "text", nullable: false),
                ScreenshotPath = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                Status = table.Column<int>(type: "integer", nullable: false),
                ClosedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                ClosedBy = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BugReports", x => x.Id);
                table.ForeignKey(
                    name: "FK_BugReports_Projects_ProjectId",
                    column: x => x.ProjectId,
                    principalTable: "Projects",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_BugReportKeys_KeyHash",
            table: "BugReportKeys",
            column: "KeyHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_BugReportKeys_ProjectId",
            table: "BugReportKeys",
            column: "ProjectId");

        migrationBuilder.CreateIndex(
            name: "IX_BugReports_ProjectId_ReportId",
            table: "BugReports",
            columns: new[] { "ProjectId", "ReportId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_BugReports_ProjectId_Status_CreatedAt",
            table: "BugReports",
            columns: new[] { "ProjectId", "Status", "CreatedAt" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "BugReportKeys");

        migrationBuilder.DropTable(
            name: "BugReports");
    }
}
