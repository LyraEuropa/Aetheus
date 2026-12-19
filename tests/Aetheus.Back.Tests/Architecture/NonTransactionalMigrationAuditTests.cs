// SPDX-License-Identifier: EUPL-1.2
using System.Reflection;
using Aetheus.Back.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// EF Core warns (Migrations[20410]) when a migration mixes a non-transactional operation
/// (<c>migrationBuilder.Sql(..., suppressTransaction: true)</c>, e.g. <c>CREATE INDEX CONCURRENTLY</c>) with other
/// operations: if the app stops halfway, the migration is left partially applied. The warning is ignored for the
/// host and the migration bundle (<see cref="MigrationWarningConfiguration"/>) only because three shipped,
/// immutable migrations do exactly that. This guard keeps the protection the warning gave: every other migration
/// holding a non-transactional operation must hold nothing else, so it is split into one operation per migration.
/// </summary>
public sealed class NonTransactionalMigrationAuditTests
{
    /// <summary>The shipped migrations that mix non-transactional operations with others (immutable). Never add one.</summary>
    private static readonly string[] AllowedMixedMigrations =
    [
        "20260706111256_AddTaskAndReleaseRetentionIndexes",
        "20261121071437_AnalysisRetentionDetailIndexes",
        "20261125201500_VulnerabilityAffectedPackageEcosystemAdvisoryIdIndex",
    ];

    [Fact]
    public void OnlyTheThreeShippedMigrations_MixNonTransactionalOperationsWithOthers()
    {
        var mixed = MixedNonTransactionalMigrations(MigrationAssembly());

        Assert.True(
            mixed.Order(StringComparer.Ordinal).SequenceEqual(AllowedMixedMigrations.Order(StringComparer.Ordinal)),
            "Migrations that mix a non-transactional operation (suppressTransaction: true) with other operations must be " +
            "exactly the three shipped ones. Found: [" + string.Join(", ", mixed) + "]. A new non-transactional operation " +
            "(CREATE INDEX CONCURRENTLY, ...) goes in its own migration, as the only operation of that migration (one " +
            "operation per migration).");
    }

    [Fact]
    public void TheScan_FlagsAMigrationThatMixesANonTransactionalOperationWithAnother_AndOnlyThat()
    {
        // Scratch migrations of the test assembly, never applied: one mixed, one single non-transactional operation,
        // one transactional pair.
        var mixed = MixedNonTransactionalMigrations(typeof(NonTransactionalMigrationAuditTests).Assembly);

        Assert.Equal(["Scratch_Mixed"], mixed.Select(id => id[(id.IndexOf('_', StringComparison.Ordinal) + 1)..]));
    }

    private static Assembly MigrationAssembly() => typeof(AppDbContext).Assembly;

    private static List<string> MixedNonTransactionalMigrations(Assembly assembly)
    {
        var mixed = new List<string>();
        foreach (var type in assembly.GetTypes().Where(t => t is { IsAbstract: false } && t.IsSubclassOf(typeof(Migration))))
        {
            var id = type.GetCustomAttribute<MigrationAttribute>()?.Id;
            if (id is null)
                continue;
            var migration = (Migration)Activator.CreateInstance(type)!;
            // The migrations branch on the provider (the CONCURRENTLY path is the Npgsql one).
            migration.ActiveProvider = "Npgsql.EntityFrameworkCore.PostgreSQL";
            var operations = migration.UpOperations;
            var nonTransactional = operations.OfType<SqlOperation>().Count(operation => operation.SuppressTransaction);
            if (nonTransactional > 0 && operations.Count > 1)
                mixed.Add(id);
        }

        return mixed;
    }

    [Migration("00000000000001_Scratch_Mixed")]
    private sealed class ScratchMixed : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SELECT 1;", suppressTransaction: true);
            migrationBuilder.Sql("SELECT 2;");
        }
    }

    [Migration("00000000000002_Scratch_Single")]
    private sealed class ScratchSingle : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("SELECT 1;", suppressTransaction: true);
    }

    [Migration("00000000000003_Scratch_Transactional")]
    private sealed class ScratchTransactional : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SELECT 1;");
            migrationBuilder.Sql("SELECT 2;");
        }
    }
}
