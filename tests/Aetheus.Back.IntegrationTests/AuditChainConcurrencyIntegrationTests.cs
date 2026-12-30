// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Net.Http.Json;
using Aetheus.Back.Components.Audit;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// The audit chain when several audited actions overlap, over HTTP and on real PostgreSQL: a request that writes
/// several audit entries in one transaction (a batch of policies) used to freeze with any other audited action until
/// the 30 s command timeout, up to four times in a row.
/// </summary>
public sealed class AuditChainConcurrencyIntegrationTests(PostgresFixture fixture, ITestOutputHelper output)
    : IClassFixture<PostgresFixture>
{
    /// <summary>The freeze lasted 30 s at least; the measured time of each round is in the output.</summary>
    private static readonly TimeSpan Frozen = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PolicyBatches_AndOtherAuditedSaves_DoNotFreezeEachOther()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        for (var round = 0; round < 25; round++)
        {
            var first = await RbacAuditSeed.SeedTenantAsync(factory.Services, $"aua{round}");
            var second = await RbacAuditSeed.SeedTenantAsync(factory.Services, $"aub{round}");
            var other = await RbacAuditSeed.SeedTenantAsync(factory.Services, $"auc{round}");

            var watch = Stopwatch.StartNew();
            await Task.WhenAll(
                [BatchAsync(admin, first.ProjectId), BatchAsync(admin, second.ProjectId), SavesAsync(admin, other.ProjectId)])
                .WaitAsync(Frozen, Ct);
            output.WriteLine($"round {round}: {watch.ElapsedMilliseconds} ms");
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var chain = await scope.ServiceProvider.GetRequiredService<IAuditChainService>().VerifyChainAsync(Ct);
        Assert.True(chain.IsValid, chain.ErrorMessage);
        // 25 rounds of two batches of 5 rules and 3 saves, plus what the seed and the sign-in wrote.
        Assert.True(chain.TotalEntries >= 25 * 13, $"{chain.TotalEntries} entries");
    }

    private static async Task BatchAsync(HttpClient admin, int projectId)
    {
        var items = Enumerable.Range(0, 5).Select(i => new
        {
            policy = new { policyKey = $"custom.rule-{i}", name = $"Rule {i}", severityThreshold = "High", behavior = "Block" },
        });
        using var response = await admin.PostAsJsonAsync($"/api/analysis/projects/{projectId}/policies/batch", new { items }, Ct);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
    }

    private static async Task SavesAsync(HttpClient admin, int projectId)
    {
        for (var version = 0; version < 3; version++)
        {
            using var response = await admin.PutAsJsonAsync($"/api/analysis/quality-settings/projects/{projectId}",
                new { version, settings = new Dictionary<string, object> { ["complexity.maximum"] = 20 + version } }, Ct);
            Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        }
    }
}
