// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Aetheus.Back.Components.Analysis.Quality;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>PLAN-004, lot 1, on PostgreSQL and over HTTP: rights, tenant isolation, versions and conflicts of the quality
/// settings, malformed bodies, and what a later version stored.</summary>
public sealed class QualitySettingsIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private const string Root = "/api/analysis/quality-settings";
    private const string Minimum = QualitySettingKeys.LineCoverageMinimum;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EachLevel_IsSaved_AndGivesItsOriginToTheProject()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "qsl");
        var project = $"{Root}/projects/{tenant.ProjectId}";
        var organization = $"{Root}/organizations/{tenant.OrganizationId}";
        var platformVersion = (await ReadAsync(admin, $"{Root}/platform")).Version;

        await SaveAsync(admin, $"{Root}/platform", platformVersion, (Minimum, 81), ("complexity.maximum", 12));
        await SaveAsync(admin, organization, 0, (Minimum, 82), ("duplication.maximum", 2));
        var saved = await SaveAsync(admin, project, 0, (Minimum, 60));

        Assert.Equal((AnalysisPolicyScope.Project, 1), (saved.Scope, saved.Version));
        Assert.Equal([Minimum], saved.Settings.Keys);
        Assert.Equal([AnalysisPolicyScope.Global, AnalysisPolicyScope.Organization], saved.Inherited.Select(level => level.Scope));
        AssertEffective(saved, Minimum, 60, AnalysisPolicyScope.Project, $"{tenant.Marker}-project");
        // The B at 65 of Aetheus is brought back to the minimum of the project.
        AssertEffective(saved, QualitySettingKeys.LineCoverageB, 60, AnalysisPolicyScope.Project, $"{tenant.Marker}-project");
        AssertEffective(saved, "duplication.maximum", 2, AnalysisPolicyScope.Organization, tenant.Marker);
        AssertEffective(saved, "complexity.maximum", 12, AnalysisPolicyScope.Global, null);
        AssertEffective(saved, "architecture.cycles.maximum", 0, AnalysisPolicyScope.System, null);

        // Back to the inherited value: the key is left out.
        var inherited = await SaveAsync(admin, project, 1);
        AssertEffective(inherited, Minimum, 82, AnalysisPolicyScope.Organization, tenant.Marker);
        // The same document again is no new version.
        Assert.Equal(2, (await SaveAsync(admin, project, 2)).Version);

        var revisions = await admin.GetFromJsonAsync<PaginatedResult<QualitySettingsRevisionDto>>(
            $"{project}/revisions?page=1&pageSize=1", IntegrationJsonOptions.Default, Ct);
        Assert.Equal((2, 2), (revisions!.TotalCount, Assert.Single(revisions.Items).Version));
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var logged = await db.AuditLogs.AsNoTracking().Where(log => log.Action == "QualitySettingsSaved"
            && log.Details!.StartsWith($"scope=project:{tenant.ProjectId};")).OrderBy(log => log.Id).Select(log => log.Details).ToListAsync(Ct);
        Assert.Equal([$"scope=project:{tenant.ProjectId};version=1;changed={Minimum}",
            $"scope=project:{tenant.ProjectId};version=2;changed={Minimum}"], logged);
    }

    [Fact]
    public async Task AReader_ReadsTheProject_AndChangesNothing()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "qsr");
        var reader = await IntegrationUsers.CreateAsync(factory.Services, "quality-reader",
            [new IntegrationUsers.Grant(ResourceType.Project, tenant.ProjectId, Permission.Read)], tenant.OrganizationId);
        using var client = await IntegrationUsers.LoginClientAsync(factory, reader.Username);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{Root}/projects/{tenant.ProjectId}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{Root}/projects/{tenant.ProjectId}/revisions", Ct)).StatusCode);
        foreach (var refused in new[] { $"projects/{tenant.ProjectId}", $"organizations/{tenant.OrganizationId}", "platform" })
            Assert.Equal(HttpStatusCode.Forbidden, (await PutAsync(client, $"{Root}/{refused}", 0, (Minimum, 10))).StatusCode);
        foreach (var refused in new[] { $"organizations/{tenant.OrganizationId}", "platform", $"organizations/{tenant.OrganizationId}/revisions", "platform/revisions" })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{Root}/{refused}", Ct)).StatusCode);
        Assert.Equal(0, (await ReadAsync(client, $"{Root}/projects/{tenant.ProjectId}")).Version);
    }

    /// <summary>The settings of organization A never reach B: neither by the rights of a user of B, nor in the values in
    /// force of B's project.</summary>
    [Fact]
    public async Task TheSettingsOfAnOrganization_StayInIt()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "qsa");
        var b = await RbacAuditSeed.SeedTenantAsync(factory.Services, "qsb");
        await SaveAsync(admin, $"{Root}/organizations/{a.OrganizationId}", 0, ("findings.others_b_up_to", 77));
        await SaveAsync(admin, $"{Root}/projects/{a.ProjectId}", 0, ("complexity.maximum", 99));
        var user = await IntegrationUsers.CreateAsync(factory.Services, "quality-b",
            [new IntegrationUsers.Grant(ResourceType.Project, null, Permission.Admin)], b.OrganizationId);
        using var client = await IntegrationUsers.LoginClientAsync(factory, user.Username);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{Root}/projects/{a.ProjectId}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{Root}/projects/{a.ProjectId}/revisions", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PutAsync(client, $"{Root}/projects/{a.ProjectId}", 1, (Minimum, 1))).StatusCode);
        var own = await SaveAsync(client, $"{Root}/projects/{b.ProjectId}", 0, (Minimum, 90));

        AssertEffective(own, "findings.others_b_up_to", 5, AnalysisPolicyScope.System, null);
        AssertEffective(own, "complexity.maximum", 15, AnalysisPolicyScope.System, null);
        Assert.DoesNotContain(own.Inherited, level => level.Scope == AnalysisPolicyScope.Organization);
        Assert.Equal(1, (await ReadAsync(admin, $"{Root}/projects/{a.ProjectId}")).Version);
        // The same through the entry point of the engine.
        await using var scope = factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IQualitySettingsService>();
        Assert.Equal(77, QualitySettingsMerge.Merge(await service.GetProjectLevelsAsync(a.ProjectId, Ct)).OtherFindingsUpToB);
        Assert.Equal(5, QualitySettingsMerge.Merge(await service.GetProjectLevelsAsync(b.ProjectId, Ct)).OtherFindingsUpToB);
    }

    [Fact]
    public async Task ASaveOnAnOldVersion_Is409_AndAWrongValue_Is400_AndNothingIsWritten()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "qsc");
        var route = $"{Root}/projects/{tenant.ProjectId}";
        await SaveAsync(admin, route, 0, (Minimum, 90));

        using (factory.QuietConsoleForProvokedRefusals())
        {
            Assert.Equal(HttpStatusCode.Conflict, (await PutAsync(admin, route, 0, (Minimum, 10))).StatusCode);
            using var invalid = await PutAsync(admin, route, 1, (Minimum, 850), ("coverage.ligne", 1));
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            var error = await invalid.Content.ReadFromJsonAsync<ApiError>(IntegrationJsonOptions.Default, Ct);
            Assert.Equal([QualitySettingError.OutOfBounds, QualitySettingError.UnknownKey], error!.Problems!.Select(problem => problem.Code));
            Assert.Equal(HttpStatusCode.NotFound, (await PutAsync(admin, $"{Root}/projects/2000000000", 0, (Minimum, 10))).StatusCode);
        }
        var after = await ReadAsync(admin, route);
        Assert.Equal((1, 90d), (after.Version, after.Settings[Minimum].GetDouble()));
    }

    /// <summary>Two saves that both read the same version and pass its check: the database decides, one is written and the
    /// other is refused, for the first row of a level as for a later version.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoSavesOfTheSameVersion_AtOnce_WriteOne(bool alreadySaved)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "qst");
        var target = QualitySettingsTarget.Project(tenant.ProjectId);
        await using var first = factory.Services.CreateAsyncScope();
        await using var second = factory.Services.CreateAsyncScope();
        if (alreadySaved)
            await first.ServiceProvider.GetRequiredService<IQualitySettingsService>().SaveAsync(target, Request(0, (Minimum, 80)), "zz", Ct);
        var mine = first.ServiceProvider.GetRequiredService<IQualitySettingsRepository>();
        var theirs = second.ServiceProvider.GetRequiredService<IQualitySettingsRepository>();
        var myRow = await mine.FindAsync(target, Ct) ?? new QualitySettings { ProjectId = tenant.ProjectId };
        var theirRow = await theirs.FindAsync(target, Ct) ?? new QualitySettings { ProjectId = tenant.ProjectId };
        foreach (var (row, json) in new[] { (myRow, """{"coverage.line.minimum":91}"""), (theirRow, """{"coverage.line.minimum":92}""") })
            (row.DocumentJson, row.Version, row.UpdatedBy) = (json, row.Version + 1, "zz");

        var mark = factory.Warnings.Mark();

        Assert.True(await mine.TrySaveAsync(myRow, Ct));
        Assert.False(await theirs.TrySaveAsync(theirRow, Ct));

        // On a level already saved, the version alone refuses it: no constraint fails, so Entity Framework logs no failure.
        if (alreadySaved)
            Assert.DoesNotContain(factory.Warnings.Since(mark), line => line.Contains("EntityFrameworkCore", StringComparison.Ordinal));

        await using var read = factory.Services.CreateAsyncScope();
        var after = await read.ServiceProvider.GetRequiredService<IQualitySettingsService>().GetAsync(target, Ct);
        Assert.Equal((alreadySaved ? 2 : 1, 91d), (after.Version, after.Settings[Minimum].GetDouble()));
    }

    /// <summary>A body that would empty the level, keep one of two values or break the reader is refused, and writes
    /// nothing.</summary>
    [Theory]
    [InlineData("""{"version":1}""")]
    [InlineData("""{"version":1,"settings":null}""")]
    [InlineData("""{"version":1,"settings":{"coverage.line.minimum":10,"coverage.line.minimum":20}}""")]
    [InlineData("""{"version":1,"settings":{"coverage.line.minimum":10},"settings":{}}""")]
    [InlineData("""{"version":1,"settings":{"duplication.exclude":["a/\ud800"]}}""")]
    [InlineData("""{"version":1,"settings":{"findings.high":"\ud800"}}""")]
    [InlineData("""{"version":1,"settings":{"coverage.\ud800":1}}""")]
    public async Task AMalformedBody_Is400_AndTheLevelStays(string body)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "qsm");
        var route = $"{Root}/projects/{tenant.ProjectId}";
        await SaveAsync(admin, route, 0, (Minimum, 90));

        using (factory.QuietConsoleForProvokedRefusals())
        {
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await admin.PutAsync(route, content, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest,
                $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
        }

        var after = await ReadAsync(admin, route);
        Assert.Equal((1, 90d), (after.Version, after.Settings[Minimum].GetDouble()));
    }

    /// <summary>Back on this version after a later one stored a key it does not know: the pages and the engine still read the
    /// level, the analysis names it in one warning, and a save keeps the key and says so.</summary>
    [Fact]
    public async Task AKeyOfALaterVersion_IsIgnored_Told_AndKeptByASave()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "qsv");
        var organization = $"{Root}/organizations/{tenant.OrganizationId}";
        await SaveAsync(admin, organization, 0, (Minimum, 90));
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.QualitySettings.SingleAsync(settings => settings.OrganizationId == tenant.OrganizationId, Ct);
        row.DocumentJson = """{"coverage.line.minimum":90,"later.setting":{"a":1}}""";
        await db.SaveChangesAsync(Ct);
        var mark = factory.Warnings.Mark();

        var project = await ReadAsync(admin, $"{Root}/projects/{tenant.ProjectId}");

        AssertEffective(project, Minimum, 90, AnalysisPolicyScope.Organization, tenant.Marker);
        Assert.Equal(["later.setting"], Assert.Single(project.Inherited, level => level.Scope == AnalysisPolicyScope.Organization).Unread);
        // The page shows the key, so it logs nothing; the analysis is the one that says it.
        Assert.DoesNotContain(factory.Warnings.Since(mark), line => line.Contains("Quality settings", StringComparison.Ordinal));
        var service = scope.ServiceProvider.GetRequiredService<IQualitySettingsService>();
        Assert.Equal(90, QualitySettingsMerge.Merge(await service.GetProjectLevelsAsync(tenant.ProjectId, Ct)).LineCoverage.A);
        var warning = Assert.Single(factory.Warnings.Since(mark), line => line.Contains("Quality settings", StringComparison.Ordinal));
        Assert.Contains($"Organization {tenant.Marker}, version 1", warning, StringComparison.Ordinal);
        Assert.Contains("later.setting", warning, StringComparison.Ordinal);

        var saved = await SaveAsync(admin, organization, 1, (Minimum, 80));

        Assert.Equal((2, "later.setting"), (saved.Version, Assert.Single(saved.Unread)));
        Assert.Equal([Minimum], saved.Settings.Keys);
        Assert.Equal("""{"coverage.line.minimum":80,"later.setting":{"a":1}}""", await db.QualitySettings.AsNoTracking()
            .Where(settings => settings.OrganizationId == tenant.OrganizationId).Select(settings => settings.DocumentJson).SingleAsync(Ct));
        Assert.True(await db.AuditLogs.AnyAsync(log => log.Action == "QualitySettingsSaved" && log.Details
            == $"scope=organization:{tenant.OrganizationId};version=2;changed={Minimum};keptUnread=later.setting", Ct));
        // The API itself stays strict.
        using (factory.QuietConsoleForProvokedRefusals())
            Assert.Equal(HttpStatusCode.BadRequest, (await PutAsync(admin, organization, 2, ("later.setting", 1))).StatusCode);
    }

    private static void AssertEffective(QualitySettingsDto settings, string key, double value, AnalysisPolicyScope scope, string? name)
    {
        var setting = settings.Effective.Single(item => item.Key == key);
        Assert.Equal((value, scope, name), (setting.Value.GetDouble(), setting.Scope, setting.Name));
    }

    private static async Task<QualitySettingsDto> ReadAsync(HttpClient client, string route) =>
        (await client.GetFromJsonAsync<QualitySettingsDto>(route, IntegrationJsonOptions.Default, Ct))!;

    private static async Task<QualitySettingsDto> SaveAsync(HttpClient client, string route, int version, params (string Key, object Value)[] values)
    {
        using var response = await PutAsync(client, route, version, values);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<QualitySettingsDto>(IntegrationJsonOptions.Default, Ct))!;
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient client, string route, int version, params (string Key, object Value)[] values) =>
        client.PutAsJsonAsync(route, Request(version, values), IntegrationJsonOptions.Default, Ct);

    private static SaveQualitySettingsRequest Request(int version, params (string Key, object Value)[] values) => new()
    {
        Version = version,
        Settings = values.ToDictionary(value => value.Key, value => JsonSerializer.SerializeToElement(value.Value))
    };
}
