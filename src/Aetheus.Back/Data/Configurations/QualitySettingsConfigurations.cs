// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Aetheus.Back.Data.Configurations;

internal sealed class QualitySettingsConfiguration : IEntityTypeConfiguration<QualitySettings>
{
    public void Configure(EntityTypeBuilder<QualitySettings> builder)
    {
        builder.Property(e => e.DocumentJson).HasMaxLength(200_000).IsRequired();
        builder.Property(e => e.UpdatedBy).HasMaxLength(256).IsRequired();
        builder.Property(e => e.Version).IsConcurrencyToken();
        builder.HasIndex(e => new { e.OrganizationId, e.ProjectId }).IsUnique().AreNullsDistinct(false);
        builder.HasIndex(e => e.ProjectId);
        builder.HasOne(e => e.Organization).WithMany().HasForeignKey(e => e.OrganizationId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(e => e.Project).WithMany().HasForeignKey(e => e.ProjectId).OnDelete(DeleteBehavior.Cascade);
        builder.ToTable(table => table.HasCheckConstraint(
            "CK_QualitySettings_AtMostOneOwner", "\"OrganizationId\" IS NULL OR \"ProjectId\" IS NULL"));
    }
}

internal sealed class QualitySettingsRevisionConfiguration : IEntityTypeConfiguration<QualitySettingsRevision>
{
    public void Configure(EntityTypeBuilder<QualitySettingsRevision> builder)
    {
        builder.Property(e => e.DocumentJson).HasMaxLength(200_000).IsRequired();
        builder.Property(e => e.CreatedBy).HasMaxLength(256).IsRequired();
        builder.HasIndex(e => new { e.QualitySettingsId, e.Version }).IsUnique();
        builder.HasOne(e => e.QualitySettings).WithMany(e => e.Revisions)
            .HasForeignKey(e => e.QualitySettingsId).OnDelete(DeleteBehavior.Cascade);
    }
}
