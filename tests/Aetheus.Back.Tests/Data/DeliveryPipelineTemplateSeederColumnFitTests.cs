// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Seeding;
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;

namespace Aetheus.Back.Tests.DataSeed;

/// <summary>Input contract of <see cref="DeliveryPipelineTemplateSeeder"/>: the in-memory provider ignores
/// column lengths, so a shipped template that outgrows the <c>YamlContent</c> column would only fail on
/// PostgreSQL (22001) at backend startup. This test makes it fail here instead.</summary>
public sealed class DeliveryPipelineTemplateSeederColumnFitTests
{
    [Fact]
    public async Task SeedAsync_EverySeededTemplateVersionFitsTheYamlContentColumn()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        await using var db = new AppDbContext(options);
        db.Organizations.Add(new Organization
        {
            Name = "Aetheus",
            Slug = "aetheus",
            CreatedAt = DateTime.UnixEpoch,
            UpdatedAt = DateTime.UnixEpoch
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 19, 12, 0, 0, TimeSpan.Zero));
        var seeder = new DeliveryPipelineTemplateSeeder(db, clock, lease: LeaderLeaseDouble.Leader());

        await seeder.SeedAsync(TestContext.Current.CancellationToken);

        var maxLength = db.Model.FindEntityType(typeof(PipelineTemplateVersion))!
            .FindProperty(nameof(PipelineTemplateVersion.YamlContent))!.GetMaxLength();
        Assert.NotNull(maxLength);
        var templates = await db.PipelineTemplates
            .Include(template => template.Versions)
            .ToListAsync(TestContext.Current.CancellationToken);
        var versions = templates
            .SelectMany(template => template.Versions.Select(version => (template.Name, version.Version, version.YamlContent.Length)))
            .ToList();
        Assert.NotEmpty(versions);
        var tooLong = versions.Where(version => version.Length > maxLength).ToList();
        Assert.True(tooLong.Count == 0,
            "Seeded template versions longer than the YamlContent column (" + maxLength + "): "
            + string.Join(", ", tooLong.Select(version => $"{version.Name}@{version.Version} ({version.Length})")));
    }
}
