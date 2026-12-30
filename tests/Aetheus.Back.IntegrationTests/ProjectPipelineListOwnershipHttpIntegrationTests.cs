// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// DET-30: what the interface and <c>aetheus-prod.ps1</c> rely on to tell a project's own pipelines from those of its
/// environments and servers in <c>GET /api/Pipelines?projectId=</c>. Real: HTTP, authorization and PostgreSQL.
/// </summary>
public sealed class ProjectPipelineListOwnershipHttpIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>, IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly AetheusWebApplicationFactory _host = new(fixture.ConnectionString);

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    [Fact]
    public async Task TheList_NamesTheProjectOnItsOwnPipelinesOnly_AndTheServerRefusesTheOthersForARelease()
    {
        var tenant = await RbacAuditSeed.SeedTenantAsync(_host.Services, "owned");
        using var admin = await IntegrationUsers.AdminClientAsync(_host);
        var name = $"{tenant.Marker}-pipeline";
        // A trigger step alone needs no workspace: the launch is prepared, and the project check is what refuses it.
        var yaml = $"name: foreign\nstages:\n  - name: Go\n    steps:\n      - name: Start\n        type: trigger\n        pipeline: {name}";
        Pipeline Named() => new() { Name = name, YamlDefinition = yaml, CreatedByUsername = "admin" };
        var ofEnvironment = Named();
        ofEnvironment.EnvironmentId = tenant.EnvironmentId;
        var ofServer = Named();
        ofServer.ProjectServerId = tenant.ProjectServerId;
        var release = new Release { ProjectId = tenant.ProjectId, Version = "1.0.0", Status = ReleaseStatus.Detected, DetectedAt = DateTime.UtcNow };
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.AddRange(ofEnvironment, ofServer, release);
            await db.SaveChangesAsync(Ct);
        }

        var listed = await admin.GetFromJsonAsync<PaginatedResult<PipelineDto>>(
            $"/api/Pipelines?projectId={tenant.ProjectId}&page=1&pageSize=200", IntegrationJsonOptions.Default, Ct);

        // Three pipelines of the same name, and one field that tells the project's.
        Assert.Equal(new[] { tenant.PipelineId, ofEnvironment.Id, ofServer.Id }.Order(), listed!.Items.Select(row => row.Id).Order());
        Assert.All(listed.Items, row => Assert.Equal(name, row.Name));
        Assert.Equal(tenant.PipelineId, Assert.Single(listed.Items, row => row.ProjectId == tenant.ProjectId).Id);
        Assert.All(listed.Items.Where(row => row.Id != tenant.PipelineId), row => Assert.Null(row.ProjectId));

        foreach (var foreign in new[] { ofEnvironment.Id, ofServer.Id })
        {
            using (_host.QuietConsoleForProvokedRefusals())
            using (var refused = await admin.PostAsJsonAsync(
                $"/api/releases/{release.Id}/build", new TriggerReleaseBuildRequest { PipelineId = foreign }, IntegrationJsonOptions.Default, Ct))
            {
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                Assert.Contains("Pipeline does not belong to the release", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            }
        }
    }
}
