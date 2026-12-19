// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.DailyRecap;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// Recette R-21 on real PostgreSQL, after the migration chain ran: the five server figures an agent may fail to
/// read are nullable columns, a row holding none of them is stored and read back as absent (never 0), and the
/// daily recap reads the newest disk the agent really measured, skipping a newer row without one.
/// </summary>
public sealed class AbsentServerMetricFiguresIntegrationTests(PostgresFixture fixture) : RelationalTestBase(fixture)
{
    private static readonly DateTime Measured = new(2026, 11, 19, 8, 0, 0, DateTimeKind.Utc);

    private static async Task<Server> SeedServerAsync(AppDbContext db, CancellationToken ct)
    {
        var organization = new Organization { Name = $"absent-{Guid.NewGuid():N}", Slug = $"a{Guid.NewGuid():N}"[..12] };
        db.Organizations.Add(organization);
        await db.SaveChangesAsync(ct);
        var server = new Server { Name = "absent-figures", Hostname = "absent-figures.test", OrganizationId = organization.Id };
        db.Servers.Add(server);
        await db.SaveChangesAsync(ct);
        return server;
    }

    [Fact]
    public async Task ARowWithoutTheFiveFigures_IsStoredAndReadBackAsAbsent_AndARealZeroStaysZero()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        int absentId, zeroId;
        await using (var db = NewContext())
        {
            var server = await SeedServerAsync(db, ct);
            var absent = new ServerMetric { ServerId = server.Id, Timestamp = Measured };
            var zero = new ServerMetric
            {
                ServerId = server.Id,
                Timestamp = Measured.AddSeconds(30),
                CpuPercent = 0,
                MemoryUsedMb = 0,
                MemoryTotalMb = 0,
                DiskUsedGb = 0,
                DiskTotalGb = 0
            };
            db.ServerMetrics.AddRange(absent, zero);
            await db.SaveChangesAsync(ct);
            (absentId, zeroId) = (absent.Id, zero.Id);
        }

        await using var read = NewContext();
        var storedAbsent = await read.ServerMetrics.AsNoTracking().SingleAsync(metric => metric.Id == absentId, ct);
        var storedZero = await read.ServerMetrics.AsNoTracking().SingleAsync(metric => metric.Id == zeroId, ct);

        Assert.Null(storedAbsent.CpuPercent);
        Assert.Null(storedAbsent.MemoryUsedMb);
        Assert.Null(storedAbsent.MemoryTotalMb);
        Assert.Null(storedAbsent.DiskUsedGb);
        Assert.Null(storedAbsent.DiskTotalGb);
        Assert.Equal(0d, storedZero.CpuPercent);
        Assert.Equal(0d, storedZero.MemoryUsedMb);
        Assert.Equal(0d, storedZero.DiskTotalGb);
    }

    [Fact]
    public async Task TheDailyRecapDisk_IsTheNewestOneReallyMeasured_NotANewerRowWithoutDisk()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        await using (var db = NewContext())
        {
            var server = await SeedServerAsync(db, ct);
            db.ServerMetrics.AddRange(
                new ServerMetric { ServerId = server.Id, Timestamp = Measured, DiskUsedGb = 50, DiskTotalGb = 100 },
                new ServerMetric { ServerId = server.Id, Timestamp = Measured.AddMinutes(5) });
            await db.SaveChangesAsync(ct);
        }

        await using var read = NewContext();
        var facts = (await new DailyRecapRepository(read).GetServerFactsAsync(ct)).Single(f => f.Name == "absent-figures");

        Assert.Equal(50d, facts.DiskUsedGb);
        Assert.Equal(100d, facts.DiskTotalGb);
        Assert.Equal(Measured, facts.DiskMeasuredAtUtc);
    }
}
