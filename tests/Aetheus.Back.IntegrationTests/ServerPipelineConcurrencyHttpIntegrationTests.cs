// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Text;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>D21-27 on the real host: the number of concurrent pipeline runs of a server is required. A body without it is
/// refused and changes nothing, instead of putting the server back to the default without a word.</summary>
public sealed class ServerPipelineConcurrencyHttpIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("{}", HttpStatusCode.BadRequest, 3)]
    [InlineData("", HttpStatusCode.BadRequest, 3)]
    [InlineData("""{"maxConcurrentPipelineRuns":null}""", HttpStatusCode.BadRequest, 3)]
    [InlineData("""{"maxConcurrentPipelineRuns":11}""", HttpStatusCode.BadRequest, 3)]
    [InlineData("""{"maxConcurrentPipelineRuns":2}""", HttpStatusCode.OK, 2)]
    public async Task TheValueIsRequired_AndARefusedBodyChangesNothing(string body, HttpStatusCode expected, int stored)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var client = factory.CreateClient();
        IntegrationAuth.SetBearer(client, await IntegrationAuth.LoginAsAdminAsync(client, Ct));
        var serverId = await SeedServerAsync(factory);

        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await client.PostAsync($"/api/servers/{serverId}/pipeline-concurrency", content, Ct);

        Assert.Equal(expected, response.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(stored, await db.Servers.Where(server => server.Id == serverId)
            .Select(server => server.MaxConcurrentPipelineRuns).SingleAsync(Ct));
    }

    private static async Task<int> SeedServerAsync(AetheusWebApplicationFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var name = $"concurrency-{Guid.NewGuid():N}"[..24];
        var server = new Server
        {
            Name = name,
            Hostname = name,
            Status = ServerStatus.Online,
            MaxConcurrentPipelineRuns = 3,
            OrganizationId = await db.Organizations.Where(o => o.Slug == IntegrationUsers.DefaultOrganizationSlug)
                .Select(o => o.Id).FirstAsync(Ct)
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync(Ct);
        return server.Id;
    }
}
