// SPDX-License-Identifier: EUPL-1.2
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Aetheus.Back.Data;

/// <summary>
/// The one place that decides how EF Core reports the non-transactional operations of the shipped migrations.
/// Used by the application host and by the design-time factory (the EF bundle that production runs).
/// </summary>
public static class MigrationWarningConfiguration
{
    /// <summary>
    /// Ignores <see cref="RelationalEventId.NonTransactionalMigrationOperationWarning"/> (Migrations[20410]) only; the
    /// Migrations log category and every other warning are untouched.
    /// <para>
    /// Why: three shipped migrations (<c>AddTaskAndReleaseRetentionIndexes</c>, <c>AnalysisRetentionDetailIndexes</c>,
    /// <c>VulnerabilityAffectedPackageEcosystemAdvisoryIdIndex</c>) deliberately build their indexes with
    /// <c>CREATE INDEX CONCURRENTLY</c> (suppressTransaction) so the colour still serving keeps writing, each build
    /// guarded by a <c>DROP INDEX CONCURRENTLY IF EXISTS</c> of an invalid leftover of an interrupted build. EF warns
    /// when such an operation shares its migration with others and advises one operation per migration; the shipped
    /// migrations are immutable (<c>ShippedMigrationsImmutableAuditTests</c>), so they cannot be split.
    /// <c>NonTransactionalMigrationAuditTests</c> keeps the protection: a new migration may hold a non-transactional
    /// operation only when it is its single operation.
    /// </para>
    /// </summary>
    public static DbContextOptionsBuilder IgnoreShippedNonTransactionalMigrationWarning(this DbContextOptionsBuilder options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.ConfigureWarnings(w => w.Ignore(RelationalEventId.NonTransactionalMigrationOperationWarning));
    }
}
