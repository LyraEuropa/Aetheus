// SPDX-License-Identifier: EUPL-1.2
using System.Data.Common;
using Aetheus.Back.Components.VulnerabilityWatch;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// Recette R-10 (the 04:00 CVE watch): the stored-advisory count of a feed exceeded the 30 s command timeout nine times in
/// production. On a real PostgreSQL holding a few hundred thousand affected packages, shaped like the production table (a
/// few ecosystems carry most rows, the feeds that failed carry few), the count of a small ecosystem must be answered
/// through an index of <c>Ecosystem</c>, never by a scan of the table. The large ones are half of a table this size, which
/// the planner is right to scan: their count (D23-7d) was measured on millions of rows, not here.
/// </summary>
public sealed class StoredAdvisoryCountPlanIntegrationTests(PostgresFixture fixture) : RelationalTestBase(fixture)
{
    // Three indexes hold the ecosystem for a prefix: alone, before the advisory and after it. The planner takes any of them.
    private static readonly string[] PatternIndexes =
    [
        "IX_VulnerabilityAffectedPackages_Ecosystem_Pattern", "IX_VulnerabilityAffectedPackages_Ecosystem_AdvisoryId_Pattern",
        "IX_VulnerabilityAffectedPackages_AdvisoryId_Ecosystem_Pattern"
    ];
    private const int AdvisoriesPerChunk = 2_000;

    /// <summary>Advisories per family, each with <see cref="PackagesPerAdvisory"/> packages spread over the releases.</summary>
    private static readonly (string Family, string[] Ecosystems, int Advisories)[] Families =
    [
        ("Ubuntu", ["Ubuntu:20.04:LTS", "Ubuntu:22.04:LTS", "Ubuntu:24.04:LTS", "Ubuntu:Pro:18.04:LTS"], 9_000),
        ("Debian", ["Debian:11", "Debian:12", "Debian:13"], 6_000),
        ("npm", ["npm"], 3_000),
        ("PyPI", ["PyPI"], 2_000),
        ("NuGet", ["NuGet"], 400),
        ("RubyGems", ["RubyGems"], 300),
        ("NuGetMirror", ["NuGetMirror"], 100)
    ];

    private const int PackagesPerAdvisory = 12;

    [Fact]
    public async Task TheCountOfASmallEcosystem_IsServedByAPatternIndex_NeverByATableScan()
    {
        var ct = TestContext.Current.CancellationToken;
        await ResetAndMigrateAsync();
        await SeedAsync(ct);

        var recorder = new CommandRecorder();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(ConnectionString).AddInterceptors(recorder).Options;
        foreach (var (family, expected) in new[] { ("NuGet", 400), ("RubyGems", 300), ("Debian", 6_000), ("Ubuntu", 9_000) })
        {
            recorder.Clear();
            await using var db = new AppDbContext(options);
            var counted = await new VulnerabilityFeedRepository(db).CountStoredAdvisoriesAsync(family, ct);

            // An advisory naming several releases counts once; NuGetMirror is not NuGet.
            Assert.Equal(expected, counted);
            // The newest advisory id, then one statement per slice of advisory ids: the seed spans two slices.
            var slices = recorder.Commands.Where(command => command.Sql.Contains("\"VulnerabilityAffectedPackages\"", StringComparison.Ordinal)).ToList();
            Assert.Equal(recorder.Commands.Count - 1, slices.Count);
            Assert.Equal((Families.Sum(item => item.Advisories) + VulnerabilityFeedRepository.AdvisoryIdSlice - 1) / VulnerabilityFeedRepository.AdvisoryIdSlice, slices.Count);
            foreach (var count in slices)
            {
                var plan = await ExplainAsync(count, ct);
                TestContext.Current.TestOutputHelper?.WriteLine($"=== {family}{System.Environment.NewLine}{count.Sql}{System.Environment.NewLine}{string.Join(System.Environment.NewLine, plan)}");
                if (family is "NuGet" or "RubyGems")
                {
                    var text = string.Join(System.Environment.NewLine, plan);
                    Assert.DoesNotContain("Seq Scan on \"VulnerabilityAffectedPackages\"", text, StringComparison.Ordinal);
                    Assert.Contains(PatternIndexes, index => text.Contains(index, StringComparison.Ordinal));
                }
            }
        }
    }

    private async Task<List<string>> ExplainAsync(RecordedCommand command, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        // The text is the SQL EF Core generated for the measured query; its values travel as the recorded parameters.
#pragma warning disable CA2100
        await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS) " + command.Sql, connection);
#pragma warning restore CA2100
        foreach (var parameter in command.Parameters) explain.Parameters.Add(parameter.Clone());
        await using var reader = await explain.ExecuteReaderAsync(ct);
        var plan = new List<string>();
        while (await reader.ReadAsync(ct)) plan.Add(reader.GetString(0));
        return plan;
    }

    private async Task SeedAsync(CancellationToken ct)
    {
        var next = 0;
        foreach (var (family, ecosystems, advisories) in Families)
        {
            for (var done = 0; done < advisories; done += AdvisoriesPerChunk)
            {
                await using var db = NewContext();
                db.ChangeTracker.AutoDetectChangesEnabled = false;
                db.VulnerabilityAdvisories.AddRange(Enumerable.Range(0, Math.Min(AdvisoriesPerChunk, advisories - done)).Select(_ =>
                {
                    var number = next++;
                    return new VulnerabilityAdvisory
                    {
                        ExternalId = $"{family.ToUpperInvariant()}-{number}",
                        Source = "GHSA",
                        AffectedPackages =
                        [
                            .. Enumerable.Range(0, PackagesPerAdvisory).Select(index => new VulnerabilityAffectedPackage
                            {
                                Ecosystem = ecosystems[index % ecosystems.Length],
                                PackageName = $"package-{number}-{index}"
                            })
                        ]
                    };
                }));
                await db.SaveChangesAsync(ct);
            }
        }

        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        // The planner statistics and the visibility map, which the autovacuum would have written on a table that size.
        await using var analyze = new NpgsqlCommand("VACUUM ANALYZE \"VulnerabilityAffectedPackages\", \"VulnerabilityAdvisories\"", connection);
        await analyze.ExecuteNonQueryAsync(ct);
    }

    private sealed record RecordedCommand(string Sql, IReadOnlyList<NpgsqlParameter> Parameters);

    private sealed class CommandRecorder : DbCommandInterceptor
    {
        private readonly List<RecordedCommand> _commands = [];

        public IReadOnlyList<RecordedCommand> Commands => _commands;

        public void Clear() => _commands.Clear();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            _commands.Add(new RecordedCommand(
                command.CommandText,
                command.Parameters.Cast<NpgsqlParameter>().Select(parameter => parameter.Clone()).ToList()));
            return ValueTask.FromResult(result);
        }
    }
}
