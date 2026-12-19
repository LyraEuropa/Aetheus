using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aetheus.Back.Data.Migrations
{
    /// <summary>Drops the retired VaultSecretVersions.EncryptedValue column, step 2 of its contraction.
    /// Step 1 (20261010094003_UnmapVaultSecretVersionEncryptedValue) unmapped it in a release now live,
    /// and the secret history has stored no value since 20260924183556_VaultSecretHistoryWithoutValues.
    /// ExpandContractMigrationAuditTests and SchemaContractionRegistry.ContractMigrations record this
    /// reviewed contract drop.</summary>
    public partial class DropVaultSecretVersionEncryptedValue : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // AETHEUS_EXPAND_CONTRACT_SQL_REVIEWED: contract drop; the supported preceding release maps no
            // EncryptedValue on VaultSecretVersion after 20261010094003_UnmapVaultSecretVersionEncryptedValue,
            // preserving shared-schema rollback compatibility. The column held only empty strings.
            migrationBuilder.Sql("ALTER TABLE \"VaultSecretVersions\" DROP COLUMN IF EXISTS \"EncryptedValue\";");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Restores the shape left by 20261010094003_UnmapVaultSecretVersionEncryptedValue (NOT NULL text,
            // empty default); the values were already erased by 20260924183556_VaultSecretHistoryWithoutValues.
            migrationBuilder.AddColumn<string>(
                name: "EncryptedValue",
                table: "VaultSecretVersions",
                type: "text",
                nullable: false,
                defaultValue: "");
        }
    }
}
