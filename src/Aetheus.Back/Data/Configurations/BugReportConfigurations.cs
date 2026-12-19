// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Aetheus.Back.Data.Configurations;

internal sealed class BugReportKeyConfiguration : IEntityTypeConfiguration<BugReportKey>
{
    public void Configure(EntityTypeBuilder<BugReportKey> builder)
    {
        // An HMAC-SHA256 digest in base64 is 44 characters; the same fixed-width column as the other token hashes.
        builder.Property(e => e.KeyHash).HasMaxLength(64).IsRequired();
        builder.HasIndex(e => e.KeyHash).IsUnique();
        builder.Property(e => e.Name).HasMaxLength(BugReportLimits.MaxKeyNameLength).IsRequired();
        builder.Property(e => e.KeyPrefix).HasMaxLength(32).IsRequired();
        builder.Property(e => e.CreatedBy).HasMaxLength(256).IsRequired();
        builder.HasIndex(e => e.ProjectId);

        builder.HasOne(e => e.Project)
               .WithMany()
               .HasForeignKey(e => e.ProjectId)
               .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class BugReportConfiguration : IEntityTypeConfiguration<BugReport>
{
    public void Configure(EntityTypeBuilder<BugReport> builder)
    {
        builder.Property(e => e.AppName).HasMaxLength(128).IsRequired();
        builder.Property(e => e.AppVersion).HasMaxLength(64).IsRequired();
        builder.Property(e => e.Environment).HasMaxLength(64).IsRequired();
        builder.Property(e => e.UserId).HasMaxLength(128).IsRequired();
        builder.Property(e => e.UserName).HasMaxLength(256).IsRequired();
        builder.Property(e => e.UserRolesJson).IsRequired();
        builder.Property(e => e.PageUrl).HasMaxLength(2048).IsRequired();
        builder.Property(e => e.PageTitle).HasMaxLength(512).IsRequired();
        builder.Property(e => e.Description).IsRequired();
        builder.Property(e => e.JsStateJson).IsRequired();
        builder.Property(e => e.DotnetStateJson).IsRequired();
        builder.Property(e => e.ScreenshotPath).HasMaxLength(256);
        builder.Property(e => e.ClosedBy).HasMaxLength(256);

        // A retry of the same report is recognized by this pair, which is also what the idempotent answer reads.
        builder.HasIndex(e => new { e.ProjectId, e.ReportId }).IsUnique();
        // The inbox lists a project newest first, optionally by status.
        builder.HasIndex(e => new { e.ProjectId, e.Status, e.CreatedAt });

        builder.HasOne(e => e.Project)
               .WithMany()
               .HasForeignKey(e => e.ProjectId)
               .OnDelete(DeleteBehavior.Cascade);
    }
}
