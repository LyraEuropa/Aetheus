using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aetheus.Back.Data.Migrations
{
    /// <summary>Step 1 (unmap) of two contractions: BranchProtectionRules.RequirePullRequest (replaced by
    /// ProtectionLevel, 20261008102123_BranchProtectionLevels) and AiRunnerProfiles.Binary, ArgsTemplateJson
    /// and EnvironmentJsonEncrypted (replaced by the API settings,
    /// 20261011110402_AddAiRunnerProfileApiSettings). The entities no longer map these columns, which stay
    /// NOT NULL in the database; each gets a database default so both the preceding release, which still
    /// writes them, and this release, which omits them, can insert rows. The drops are step 2 of the
    /// contractions, in the following release (SchemaContractionRegistry).</summary>
    public partial class UnmapRetiredBranchProtectionAndAiRunnerProfileColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // AETHEUS_EXPAND_CONTRACT_SQL_REVIEWED: additive default on the retained NOT NULL boolean column.
            // It changes no stored row and supports inserts omitting the unmapped field.
            migrationBuilder.Sql("ALTER TABLE \"BranchProtectionRules\" ALTER COLUMN \"RequirePullRequest\" SET DEFAULT FALSE;");

            // AETHEUS_EXPAND_CONTRACT_SQL_REVIEWED: additive empty-string default on the retained NOT NULL
            // column; no stored row changes.
            migrationBuilder.Sql("ALTER TABLE \"AiRunnerProfiles\" ALTER COLUMN \"Binary\" SET DEFAULT '';");

            // AETHEUS_EXPAND_CONTRACT_SQL_REVIEWED: additive empty-array default on the retained NOT NULL
            // column; no stored row changes.
            migrationBuilder.Sql("ALTER TABLE \"AiRunnerProfiles\" ALTER COLUMN \"ArgsTemplateJson\" SET DEFAULT '[]';");

            // AETHEUS_EXPAND_CONTRACT_SQL_REVIEWED: additive empty-string default on the retained NOT NULL
            // column; no stored row changes. Nothing reads the column any more, in either release.
            migrationBuilder.Sql("ALTER TABLE \"AiRunnerProfiles\" ALTER COLUMN \"EnvironmentJsonEncrypted\" SET DEFAULT '';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // AETHEUS_EXPAND_CONTRACT_SQL_REVIEWED: rollback of the defaults above only. The blue-green gate
            // inspects every Sql(...) call, Down() included.
            migrationBuilder.Sql("ALTER TABLE \"BranchProtectionRules\" ALTER COLUMN \"RequirePullRequest\" DROP DEFAULT;");

            // AETHEUS_EXPAND_CONTRACT_SQL_REVIEWED: rollback of the defaults above only.
            migrationBuilder.Sql("ALTER TABLE \"AiRunnerProfiles\" ALTER COLUMN \"Binary\" DROP DEFAULT;");

            // AETHEUS_EXPAND_CONTRACT_SQL_REVIEWED: rollback of the defaults above only.
            migrationBuilder.Sql("ALTER TABLE \"AiRunnerProfiles\" ALTER COLUMN \"ArgsTemplateJson\" DROP DEFAULT;");

            // AETHEUS_EXPAND_CONTRACT_SQL_REVIEWED: rollback of the defaults above only.
            migrationBuilder.Sql("ALTER TABLE \"AiRunnerProfiles\" ALTER COLUMN \"EnvironmentJsonEncrypted\" DROP DEFAULT;");
        }
    }
}
