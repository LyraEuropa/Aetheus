using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Aetheus.Back.Data.Migrations;

/// <inheritdoc />
public partial class AddQualitySettings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "QualitySettings",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                OrganizationId = table.Column<int>(type: "integer", nullable: true),
                ProjectId = table.Column<int>(type: "integer", nullable: true),
                DocumentJson = table.Column<string>(type: "character varying(200000)", maxLength: 200000, nullable: false),
                Version = table.Column<int>(type: "integer", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UpdatedBy = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_QualitySettings", x => x.Id);
                table.CheckConstraint("CK_QualitySettings_AtMostOneOwner", "\"OrganizationId\" IS NULL OR \"ProjectId\" IS NULL");
                table.ForeignKey(
                    name: "FK_QualitySettings_Organizations_OrganizationId",
                    column: x => x.OrganizationId,
                    principalTable: "Organizations",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_QualitySettings_Projects_ProjectId",
                    column: x => x.ProjectId,
                    principalTable: "Projects",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "QualitySettingsRevisions",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                QualitySettingsId = table.Column<int>(type: "integer", nullable: false),
                Version = table.Column<int>(type: "integer", nullable: false),
                DocumentJson = table.Column<string>(type: "character varying(200000)", maxLength: 200000, nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedBy = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_QualitySettingsRevisions", x => x.Id);
                table.ForeignKey(
                    name: "FK_QualitySettingsRevisions_QualitySettings_QualitySettingsId",
                    column: x => x.QualitySettingsId,
                    principalTable: "QualitySettings",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_QualitySettings_OrganizationId_ProjectId",
            table: "QualitySettings",
            columns: new[] { "OrganizationId", "ProjectId" },
            unique: true)
            .Annotation("Npgsql:NullsDistinct", false);

        migrationBuilder.CreateIndex(
            name: "IX_QualitySettings_ProjectId",
            table: "QualitySettings",
            column: "ProjectId");

        migrationBuilder.CreateIndex(
            name: "IX_QualitySettingsRevisions_QualitySettingsId_Version",
            table: "QualitySettingsRevisions",
            columns: new[] { "QualitySettingsId", "Version" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "QualitySettingsRevisions");

        migrationBuilder.DropTable(
            name: "QualitySettings");
    }
}
