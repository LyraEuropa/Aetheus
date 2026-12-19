// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static Aetheus.Back.IntegrationTests.BugReportTestSupport;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// The inbox of a project's bug reports: reserved to the administrators of that project (Admin on it, or the
/// platform Admin), never to a reader or writer, never to another project's administrator, never to a key.
/// </summary>
public sealed class BugReportInboxHttpIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static readonly HttpStatusCode[] Refused = [HttpStatusCode.Forbidden, HttpStatusCode.NotFound];

    [Fact]
    public async Task ProjectAdministrator_ReadsListDetailScreenshotAndClosesTheReport()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var project = await SeedProjectAsync(factory, "i");
        using var platformAdmin = await IntegrationUsers.AdminClientAsync(factory);
        var (_, key) = await CreateKeyAsync(platformAdmin, project.ProjectId);
        var reportId = Guid.NewGuid();
        using var sender = factory.CreateClient();
        var id = await ReadIdAsync(await sender.SendAsync(Request(key, ReportJson(reportId), Png), ct));
        using var projectAdmin = await ClientWithAsync(factory, "pa-ok", project, Permission.Admin);

        var list = await projectAdmin.GetFromJsonAsync<PaginatedResult<BugReportSummaryDto>>(
            $"/api/projects/{project.ProjectId}/bug-reports", IntegrationJsonOptions.Default, ct);
        var line = Assert.Single(list!.Items);
        Assert.Equal(id, line.Id);
        Assert.Equal("storefront", line.AppName);
        Assert.Equal("1.4.2", line.AppVersion);
        Assert.Equal("Alice Martin", line.UserName);
        Assert.Equal("https://shop.example.test/cart?step=2", line.PageUrl);
        Assert.Equal(BugReportStatus.Open, line.Status);
        Assert.True(line.HasScreenshot);

        var detail = await projectAdmin.GetFromJsonAsync<BugReportDetailDto>(
            $"/api/projects/{project.ProjectId}/bug-reports/{id}", IntegrationJsonOptions.Default, ct);
        Assert.Equal("The save button does nothing", detail!.Description);
        Assert.Equal(["Editor", "Admin"], detail.UserRoles);
        Assert.Contains("TypeError", detail.JsStateJson, StringComparison.Ordinal);
        Assert.Contains("CartPage", detail.DotnetStateJson, StringComparison.Ordinal);

        var screenshot = await projectAdmin.GetAsync($"/api/projects/{project.ProjectId}/bug-reports/{id}/screenshot", ct);
        Assert.Equal(HttpStatusCode.OK, screenshot.StatusCode);
        Assert.Equal("image/png", screenshot.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-store", screenshot.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        Assert.Equal(Png, await screenshot.Content.ReadAsByteArrayAsync(ct));

        var closed = await projectAdmin.PutAsJsonAsync($"/api/projects/{project.ProjectId}/bug-reports/{id}/status",
            new UpdateBugReportStatusRequest { Status = BugReportStatus.Closed }, ct);
        Assert.Equal(HttpStatusCode.OK, closed.StatusCode);
        var afterClose = await closed.Content.ReadFromJsonAsync<BugReportDetailDto>(IntegrationJsonOptions.Default, ct);
        Assert.Equal(BugReportStatus.Closed, afterClose!.Status);
        Assert.NotNull(afterClose.ClosedAt);
        Assert.NotNull(afterClose.ClosedBy);

        var openOnly = await projectAdmin.GetFromJsonAsync<PaginatedResult<BugReportSummaryDto>>(
            $"/api/projects/{project.ProjectId}/bug-reports?status=Open", IntegrationJsonOptions.Default, ct);
        Assert.Empty(openOnly!.Items);
        var closedOnly = await projectAdmin.GetFromJsonAsync<PaginatedResult<BugReportSummaryDto>>(
            $"/api/projects/{project.ProjectId}/bug-reports?status=Closed", IntegrationJsonOptions.Default, ct);
        Assert.Single(closedOnly!.Items);

        var reopened = await projectAdmin.PutAsJsonAsync($"/api/projects/{project.ProjectId}/bug-reports/{id}/status",
            new UpdateBugReportStatusRequest { Status = BugReportStatus.Open }, ct);
        Assert.Equal(BugReportStatus.Open, (await reopened.Content.ReadFromJsonAsync<BugReportDetailDto>(IntegrationJsonOptions.Default, ct))!.Status);
    }

    [Fact]
    public async Task Inbox_FiltersAndSortsOnTheServer_AndRefusesAnUnknownColumn()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var project = await SeedProjectAsync(factory, "grid");
        using var platformAdmin = await IntegrationUsers.AdminClientAsync(factory);
        var (_, key) = await CreateKeyAsync(platformAdmin, project.ProjectId);
        using var sender = factory.CreateClient();
        foreach (var description in new[] { "alpha crash", "beta freeze", "gamma crash" })
            Assert.Equal(HttpStatusCode.Created, (await sender.SendAsync(Request(key, ReportJson(Guid.NewGuid(), description)), ct)).StatusCode);
        var route = $"/api/projects/{project.ProjectId}/bug-reports";

        var filtered = await platformAdmin.GetFromJsonAsync<PaginatedResult<BugReportSummaryDto>>(
            $"{route}?filters[0].field=description&filters[0].operator=Contains&filters[0].value=crash", IntegrationJsonOptions.Default, ct);
        Assert.Equal(2, filtered!.TotalCount);
        Assert.All(filtered.Items, item => Assert.Contains("crash", item.Description, StringComparison.Ordinal));

        var ascending = await platformAdmin.GetFromJsonAsync<PaginatedResult<BugReportSummaryDto>>(
            $"{route}?sortBy=description&sortDescending=false", IntegrationJsonOptions.Default, ct);
        Assert.Equal(["alpha crash", "beta freeze", "gamma crash"], ascending!.Items.Select(item => item.Description));
        var descending = await platformAdmin.GetFromJsonAsync<PaginatedResult<BugReportSummaryDto>>(
            $"{route}?sortBy=description&sortDescending=true", IntegrationJsonOptions.Default, ct);
        Assert.Equal(["gamma crash", "beta freeze", "alpha crash"], descending!.Items.Select(item => item.Description));

        Assert.Equal(HttpStatusCode.BadRequest, (await platformAdmin.GetAsync($"{route}?sortBy=reportId", ct)).StatusCode);
    }

    [Fact]
    public async Task ReaderWriterOtherProjectAdminAnonymousAndAKey_AreRefused_OnEveryInboxEndpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await SeedProjectAsync(factory, "xa");
        var b = await SeedProjectAsync(factory, "xb");
        using var platformAdmin = await IntegrationUsers.AdminClientAsync(factory);
        var (_, keyA) = await CreateKeyAsync(platformAdmin, a.ProjectId);
        using var sender = factory.CreateClient();
        var id = await ReadIdAsync(await sender.SendAsync(Request(keyA, ReportJson(Guid.NewGuid()), Png), ct));

        using var reader = await ClientWithAsync(factory, "reader", a, Permission.Read);
        using var writer = await ClientWithAsync(factory, "writer", a, Permission.Write);
        // An administrator of project B holds Admin on B only: nothing of A.
        using var adminOfB = await ClientWithAsync(factory, "admin-b", b, Permission.Admin);
        using var anonymous = factory.CreateClient();
        using var keyHolder = factory.CreateClient();
        keyHolder.DefaultRequestHeaders.Add("X-Bug-Report-Key", keyA);

        foreach (var (name, client) in new[] { ("reader", reader), ("writer", writer), ("admin of B", adminOfB), ("anonymous", anonymous), ("key", keyHolder) })
        {
            var statuses = new List<(string What, HttpStatusCode Status)>
            {
                ("list", (await client.GetAsync($"/api/projects/{a.ProjectId}/bug-reports", ct)).StatusCode),
                ("detail", (await client.GetAsync($"/api/projects/{a.ProjectId}/bug-reports/{id}", ct)).StatusCode),
                ("screenshot", (await client.GetAsync($"/api/projects/{a.ProjectId}/bug-reports/{id}/screenshot", ct)).StatusCode),
                ("status", (await client.PutAsJsonAsync($"/api/projects/{a.ProjectId}/bug-reports/{id}/status",
                    new UpdateBugReportStatusRequest { Status = BugReportStatus.Closed }, ct)).StatusCode),
                ("list keys", (await client.GetAsync($"/api/projects/{a.ProjectId}/bug-report-keys", ct)).StatusCode),
                ("create key", (await client.PostAsJsonAsync($"/api/projects/{a.ProjectId}/bug-report-keys",
                    new CreateBugReportKeyRequest { Name = "intruder" }, ct)).StatusCode),
                ("revoke key", (await client.PostAsync($"/api/projects/{a.ProjectId}/bug-report-keys/1/revoke", null, ct)).StatusCode)
            };
            foreach (var (what, status) in statuses)
                Assert.True(status is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.NotFound,
                    $"{name} reached {what}: {(int)status}");
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(BugReportStatus.Open, (await db.BugReports.AsNoTracking().SingleAsync(report => report.Id == id, ct)).Status);
        Assert.Equal(1, await db.BugReportKeys.CountAsync(key => key.ProjectId == a.ProjectId, ct));
    }

    [Fact]
    public async Task AdministratorOfProjectA_CannotReadAReportOfBThroughA_AndSeesOnlyItsOwn()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await SeedProjectAsync(factory, "ya");
        var b = await SeedProjectAsync(factory, "yb");
        using var platformAdmin = await IntegrationUsers.AdminClientAsync(factory);
        var (_, keyA) = await CreateKeyAsync(platformAdmin, a.ProjectId);
        var (_, keyB) = await CreateKeyAsync(platformAdmin, b.ProjectId);
        using var sender = factory.CreateClient();
        var idA = await ReadIdAsync(await sender.SendAsync(Request(keyA, ReportJson(Guid.NewGuid(), "report of A"), Png), ct));
        var idB = await ReadIdAsync(await sender.SendAsync(Request(keyB, ReportJson(Guid.NewGuid(), "report of B"), Png), ct));
        using var adminOfA = await ClientWithAsync(factory, "admin-a", a, Permission.Admin);

        var list = await adminOfA.GetAsync($"/api/projects/{a.ProjectId}/bug-reports", ct);
        var listBody = await list.Content.ReadAsStringAsync(ct);
        Assert.Contains("report of A", listBody, StringComparison.Ordinal);
        Assert.DoesNotContain("report of B", listBody, StringComparison.Ordinal);

        // B's report id under A's route is "not found", never B's report; on B's own route it is refused.
        Assert.Equal(HttpStatusCode.NotFound, (await adminOfA.GetAsync($"/api/projects/{a.ProjectId}/bug-reports/{idB}", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminOfA.GetAsync($"/api/projects/{a.ProjectId}/bug-reports/{idB}/screenshot", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminOfA.PutAsJsonAsync($"/api/projects/{a.ProjectId}/bug-reports/{idB}/status",
            new UpdateBugReportStatusRequest { Status = BugReportStatus.Closed }, ct)).StatusCode);
        Assert.Contains((await adminOfA.GetAsync($"/api/projects/{b.ProjectId}/bug-reports/{idB}", ct)).StatusCode, Refused);
        Assert.Contains((await adminOfA.GetAsync($"/api/projects/{b.ProjectId}/bug-reports", ct)).StatusCode, Refused);

        using var scope = factory.Services.CreateScope();
        Assert.Equal(BugReportStatus.Open,
            (await scope.ServiceProvider.GetRequiredService<AppDbContext>().BugReports.AsNoTracking().SingleAsync(report => report.Id == idB, ct)).Status);
        Assert.NotEqual(idA, idB);
    }

    [Fact]
    public async Task ProjectAdministrator_CannotMintAKey_WithAPersonalAccessToken_ButAnInteractiveSessionCan()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var project = await SeedProjectAsync(factory, "pat");
        using var admin = await ClientWithAsync(factory, "pat-admin", project, Permission.Admin);
        var pat = await admin.PostAsJsonAsync("/api/personal-access-tokens",
            new CreatePersonalAccessTokenRequest { Name = "script", Scope = PatScope.ReadWrite, ExpirationDays = 7 }, ct);
        Assert.Equal(HttpStatusCode.OK, pat.StatusCode);
        var token = (await pat.Content.ReadFromJsonAsync<CreatedPersonalAccessTokenDto>(IntegrationJsonOptions.Default, ct))!.PlaintextToken;
        using var scripted = factory.CreateClient();
        IntegrationAuth.SetBearer(scripted, token);

        var viaPat = await scripted.PostAsJsonAsync($"/api/projects/{project.ProjectId}/bug-report-keys",
            new CreateBugReportKeyRequest { Name = "from-a-token" }, ct);

        Assert.Equal(HttpStatusCode.Forbidden, viaPat.StatusCode);
        var viaSession = await admin.PostAsJsonAsync($"/api/projects/{project.ProjectId}/bug-report-keys",
            new CreateBugReportKeyRequest { Name = "from-a-session" }, ct);
        Assert.Equal(HttpStatusCode.Created, viaSession.StatusCode);
    }

    [Fact]
    public async Task DeletingTheProject_RemovesItsKeysReportsAndScreenshots()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var project = await SeedProjectAsync(factory, "del");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var (_, key) = await CreateKeyAsync(admin, project.ProjectId);
        using var sender = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Created, (await sender.SendAsync(Request(key, ReportJson(Guid.NewGuid()), Png), ct)).StatusCode);
        string folder;
        using (var scope = factory.Services.CreateScope())
        {
            folder = Path.Combine(scope.ServiceProvider.GetRequiredService<IConfiguration>()["ArtifactStorage:BasePath"]!,
                "bug-reports", project.ProjectId.ToString());
            Assert.Single(Directory.GetFiles(folder));
        }

        var deleted = await admin.DeleteAsync($"/api/projects/{project.ProjectId}", ct);
        Assert.Contains(deleted.StatusCode, new[] { HttpStatusCode.NoContent, HttpStatusCode.OK, HttpStatusCode.Accepted });
        await WaitUntilAsync(async () =>
        {
            using var scope = factory.Services.CreateScope();
            return !await scope.ServiceProvider.GetRequiredService<AppDbContext>().Projects.AnyAsync(item => item.Id == project.ProjectId, ct);
        }, ct);

        using var verify = factory.Services.CreateScope();
        var db = verify.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(0, await db.BugReports.CountAsync(report => report.ProjectId == project.ProjectId, ct));
        Assert.Equal(0, await db.BugReportKeys.CountAsync(item => item.ProjectId == project.ProjectId, ct));
        Assert.False(Directory.Exists(folder));
        // The key of a deleted project no longer authenticates.
        Assert.Equal(HttpStatusCode.Unauthorized, (await sender.SendAsync(Request(key, ReportJson(Guid.NewGuid())), ct)).StatusCode);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(200, ct);
        }
        Assert.Fail("The condition was not met within 30 seconds.");
    }

    /// <summary>A client signed in as a user who holds <paramref name="permission"/> on that one project, in its organization.</summary>
    private async Task<HttpClient> ClientWithAsync(
        AetheusWebApplicationFactory factory, string prefix, SeededProject project, Permission permission)
    {
        var user = await IntegrationUsers.CreateAsync(factory.Services, prefix,
            [new IntegrationUsers.Grant(ResourceType.Project, project.ProjectId, permission)], project.OrganizationId);
        return await IntegrationUsers.LoginClientAsync(factory, user.Username);
    }
}
