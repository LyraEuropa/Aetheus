// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using Aetheus.Back.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// A1206-1 on the real host and PostgreSQL: a scheduled job is a free shell command, so saving one takes
/// Server Admin on its own endpoint and on the generic operation endpoint. Deleting one carries no command
/// and stays a Server Write action.
/// </summary>
public sealed class CronJobPermissionHttpIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(RoleNames.Reader, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    [InlineData(RoleNames.Contributor, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.OK)]
    [InlineData(RoleNames.OrganizationAdmin, HttpStatusCode.OK, HttpStatusCode.Created, HttpStatusCode.OK)]
    public async Task SavingACommand_TakesServerAdmin_DeletingAJobServerWrite(
        string role, HttpStatusCode save, HttpStatusCode genericSave, HttpStatusCode delete)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "cron");
        var user = await RbacAuditSeed.CreateUserAsync(factory.Services, "cron", (role, tenant.OrganizationId));
        using var client = await IntegrationUsers.LoginClientAsync(factory, user.Username);
        var route = $"/api/servers/{tenant.ServerId}/cron";

        var saved = await client.PostAsJsonAsync(route,
            new CronJobSaveRequest { User = "zz-dummy", Schedule = "0 4 * * *", Command = "true" }, IntegrationJsonOptions.Default, Ct);
        Assert.True(save == saved.StatusCode, $"{role} saves a job: {saved.StatusCode} {await saved.Content.ReadAsStringAsync(Ct)}");

        var generic = await client.PostAsJsonAsync("/api/tasks/operation",
            new CreateOperationRequest { ServerId = tenant.ServerId, Name = "zz-cron", Operation = OperationKind.CronSave, Target = "zz-dummy" },
            IntegrationJsonOptions.Default, Ct);
        Assert.True(genericSave == generic.StatusCode, $"{role} queues CronSave: {generic.StatusCode} {await generic.Content.ReadAsStringAsync(Ct)}");

        using var request = new HttpRequestMessage(HttpMethod.Delete, route)
        {
            Content = JsonContent.Create(new CronJobDeleteRequest { Id = "zz-dummy", User = "zz-dummy" }, options: IntegrationJsonOptions.Default)
        };
        var deleted = await client.SendAsync(request, Ct);
        Assert.True(delete == deleted.StatusCode, $"{role} deletes a job: {deleted.StatusCode} {await deleted.Content.ReadAsStringAsync(Ct)}");

        using var scope = factory.Services.CreateScope();
        var saves = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Tasks
            .CountAsync(task => task.ServerId == tenant.ServerId && task.Operation == OperationKind.CronSave, Ct);
        Assert.Equal(role == RoleNames.OrganizationAdmin ? 2 : 0, saves);
    }
}
