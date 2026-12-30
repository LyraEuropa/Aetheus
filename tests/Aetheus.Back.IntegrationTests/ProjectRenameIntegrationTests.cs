// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using Aetheus.Back.Components.AppMonitoring;
using Aetheus.Back.Components.Projects;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Aetheus.Back.IntegrationTests;

/// <summary>VER-28 on a real PostgreSQL: a project and the supervised applications that carry its name are renamed together or
/// not at all, and the audit names each renamed application.</summary>
public sealed class ProjectRenameIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The update writes in a transaction, which the in-memory store of the unit suite refuses: the HTTP case lives here.
    [Fact]
    public async Task UpdateProject_ValidRequest_ReturnsUpdated()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var client = factory.CreateClient();
        IntegrationAuth.SetBearer(client, await IntegrationAuth.LoginAsAdminAsync(client, Ct));
        var created = await PipelineLaunchScenario.PostAsync<ProjectDto>(client, "/api/projects", new CreateProjectRequest
        {
            Name = "zz-put-before",
            Description = "Created by integration test"
        });

        var response = await client.PutAsJsonAsync($"/api/projects/{created.Id}", new UpdateProjectRequest
        {
            Name = "zz-put-after",
            Description = "Updated",
            Status = ProjectStatus.Archived,
            Tags = ["updated"]
        }, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var updated = await response.Content.ReadFromJsonAsync<ProjectDto>(IntegrationJsonOptions.Default, Ct);
        Assert.NotNull(updated);
        Assert.Equal("zz-put-after", updated.Name);
        Assert.Equal(ProjectStatus.Archived, updated.Status);
        Assert.Equal(["updated"], updated.Tags);
    }

    [Fact]
    public async Task ARename_IsAuditedForTheProjectAndForEachRenamedApplication()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "rename-audit");
        var (former, renamedId, keptId) = await SeedApplicationsAsync(factory.Services, tenant.ProjectId);

        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IProjectService>()
                .UpdateProjectAsync(tenant.ProjectId, new UpdateProjectRequest { Name = "zz-renamed" }, Ct);

        await using var read = factory.Services.CreateAsyncScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal("zz-renamed", (await db.MonitoredApps.AsNoTracking().SingleAsync(app => app.Id == renamedId, Ct)).Name);
        Assert.Equal("Chosen by the user", (await db.MonitoredApps.AsNoTracking().SingleAsync(app => app.Id == keptId, Ct)).Name);
        var application = Assert.Single(await db.AuditLogs.AsNoTracking().Where(log => log.EntityType == "MonitoredApp").ToListAsync(Ct));
        Assert.Equal(("Renamed", (int?)renamedId, $"{former} -> zz-renamed"), (application.Action, application.EntityId, application.Details));
        Assert.Equal(1, await db.AuditLogs.CountAsync(
            log => log.EntityType == "Project" && log.EntityId == tenant.ProjectId && log.Action == "Updated", Ct));
    }

    [Fact]
    public async Task WhenTheApplicationsCannotBeRenamed_TheProjectKeepsItsNameAndNothingIsAudited()
    {
        var applications = Substitute.For<IAppMonitoringService>();
        applications.FollowProjectRenameAsync(default, default!, default!, Ct)
            .ThrowsAsyncForAnyArgs(new InvalidOperationException("The applications cannot be written."));
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAppMonitoringService>();
            services.AddSingleton(applications);
        }));
        var tenant = await RbacAuditSeed.SeedTenantAsync(host.Services, "rename-undone");
        var (former, _, _) = await SeedApplicationsAsync(host.Services, tenant.ProjectId);

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var projects = scope.ServiceProvider.GetRequiredService<IProjectService>();
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => projects.UpdateProjectAsync(tenant.ProjectId, new UpdateProjectRequest { Name = "zz-half-renamed" }, Ct));
        }

        await using var read = host.Services.CreateAsyncScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(former, (await db.Projects.AsNoTracking().SingleAsync(project => project.Id == tenant.ProjectId, Ct)).Name);
        Assert.False(await db.AuditLogs.AnyAsync(log => log.EntityType == "Project" && log.EntityId == tenant.ProjectId && log.Action == "Updated", Ct));
    }

    /// <summary>One application that carries the project's name, one whose name the user chose.</summary>
    private static async Task<(string Former, int RenamedId, int KeptId)> SeedApplicationsAsync(IServiceProvider services, int projectId)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var name = (await db.Projects.SingleAsync(project => project.Id == projectId, Ct)).Name;
        var follows = new MonitoredApp { ProjectId = projectId, Name = name, Enabled = false };
        var chosen = new MonitoredApp { ProjectId = projectId, Name = "Chosen by the user", Enabled = false };
        db.MonitoredApps.AddRange(follows, chosen);
        await db.SaveChangesAsync(Ct);
        return (name, follows.Id, chosen.Id);
    }
}
