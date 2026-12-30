// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Aetheus.Back.Components.PackageRegistry;
using Aetheus.Back.Components.Shared;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// ORG25-1, the guard of the whole site: every list the server offers follows the organization chosen. The routes are read
/// from the running host, so a list added tomorrow is checked without touching this file: it must hide the rows of the
/// other organization, or carry <see cref="NotOrganizationScopedAttribute"/> with its reason. A list that shows no row of
/// the seed fails too: nothing would be proved about it.
/// </summary>
public sealed class OrganizationSelectionCoverageTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    /// <summary>What a route needs in its query to answer about one tenant's rows.</summary>
    private static readonly Dictionary<string, Func<RbacAuditSeed.Tenant, string>> Queries = new(StringComparer.OrdinalIgnoreCase)
    {
        ["api/analysis/cve-watch"] = tenant => $"organizationId={tenant.OrganizationId}",
        ["api/pipelines/schedule-plan"] = tenant => $"organizationId={tenant.OrganizationId}&from={Day(0)}&to={Day(3)}",
        ["api/vaults/names"] = tenant => $"projectId={tenant.ProjectId}",
        ["api/variable-libraries/names"] = tenant => $"projectId={tenant.ProjectId}",
        ["api/variable-libraries/suggestion-keys"] = tenant => $"projectId={tenant.ProjectId}"
    };

    /// <summary>The routes that answer numbers only. The two tenants hold the same rows, so each one's figures are equal,
    /// and differ both from those of every organization together and from those of an organization that has nothing.</summary>
    private static readonly HashSet<string> Figures = new(StringComparer.OrdinalIgnoreCase)
    {
        "api/notifications/me/unread-count",
        "api/servers/agent-compatibility-summary",
        "api/servers/agent/update-all-preview"
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EveryList_FollowsTheOrganizationChosen()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var a = await RbacAuditSeed.SeedTenantAsync(factory.Services, "cva");
        var b = await RbacAuditSeed.SeedTenantAsync(factory.Services, "cvb");
        var nothing = await SeedEmptyOrganizationAsync(factory);
        var user = await RbacAuditSeed.CreateUserAsync(factory.Services, "cover", (RoleNames.OrganizationAdmin, a.OrganizationId),
            (RoleNames.OrganizationAdmin, b.OrganizationId), (RoleNames.OrganizationAdmin, nothing.OrganizationId));
        var adminId = await AdminIdAsync(factory);
        await OrganizationSelectionSeed.AddListedRowsAsync(factory.Services, a, user.Id, adminId);
        await OrganizationSelectionSeed.AddListedRowsAsync(factory.Services, b, user.Id, adminId);
        using var member = await IntegrationUsers.LoginClientAsync(factory, user.Username);

        var problems = new List<string>();
        var routes = Lists(factory).ToList();
        Assert.NotEmpty(routes);
        foreach (var route in routes)
        {
            var proved = false;
            foreach (var (who, client) in new[] { ("site Admin", admin), ("member", member) })
            {
                var all = await ReadAsync(client.Choosing(null), route, a);
                if (all.Status == HttpStatusCode.Forbidden) continue;
                if (all.Status is not (HttpStatusCode.OK or HttpStatusCode.NoContent))
                {
                    problems.Add($"{route} ({who}): answers {(int)all.Status}, name what it needs in {nameof(Queries)}");
                    continue;
                }
                var ownA = await ReadAsync(client.Choosing(a.OrganizationId), route, a);
                var ownB = await ReadAsync(client.Choosing(b.OrganizationId), route, b);
                if (Figures.Contains(route))
                {
                    var none = await ReadAsync(client.Choosing(nothing.OrganizationId), route, nothing);
                    proved = true;
                    if (ownA.Text != ownB.Text || ownA.Text == all.Text || ownA.Text == none.Text)
                        problems.Add($"{route} ({who}): the figures do not follow the choice: all {all.Text}, one {ownA.Text}, the other {ownB.Text}, empty {none.Text}");
                    continue;
                }
                if (!Shows(all.Text, a)) continue;
                proved = true;
                if (Shows((await ReadAsync(client.Choosing(b.OrganizationId), route, a)).Text, a))
                    problems.Add($"{route} ({who}): shows the other organization's rows");
                if (!Shows(ownA.Text, a) || !Shows(ownB.Text, b))
                    problems.Add($"{route} ({who}): hides the rows of the organization chosen ({(int)ownA.Status}/{(int)ownB.Status})");
            }
            if (!proved)
                problems.Add($"{route}: shows no row of the seed, so nothing is proved: seed one in {nameof(OrganizationSelectionSeed)}, "
                    + $"or mark the endpoint {nameof(NotOrganizationScopedAttribute)} with the reason");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public async Task EveryExemption_SaysWhy()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var unexplained = factory.Services.GetServices<EndpointDataSource>().SelectMany(source => source.Endpoints)
            .Where(endpoint => endpoint.Metadata.GetMetadata<NotOrganizationScopedAttribute>() is { } exempt && exempt.Reason.Length < 20)
            .Select(endpoint => endpoint.DisplayName);

        Assert.Empty(unexplained);
    }

    /// <summary>Every GET without a route value that a signed-in user reads (an agent and a package client choose nothing).</summary>
    private static IEnumerable<string> Lists(AetheusWebApplicationFactory factory) =>
        factory.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() is not null
                && endpoint.RoutePattern.Parameters.Count == 0
                && endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET") == true
                && endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null
                && !endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(data => data.Policy == "AgentToken"
                    || data.AuthenticationSchemes == PackageRegistryAuthenticationHandler.SchemeName)
                && endpoint.Metadata.GetMetadata<NotOrganizationScopedAttribute>() is null)
            .Select(endpoint => endpoint.RoutePattern.RawText!.TrimStart('/').ToLowerInvariant())
            .Distinct()
            .Order(StringComparer.Ordinal);

    private static string Day(int offset) => DateTime.UtcNow.Date.AddDays(offset).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    /// <summary>Whether an answer holds a row of <paramref name="tenant"/>: its marker, or the number of one of its objects.</summary>
    private static bool Shows(string text, RbacAuditSeed.Tenant tenant) =>
        text.Contains(tenant.Marker, StringComparison.Ordinal)
        || Regex.IsMatch(text, $"\"(organizationId\":{tenant.OrganizationId}|projectId\":{tenant.ProjectId}|serverId\":{tenant.ServerId}|pipelineIds\":\\[([0-9]+,)*{tenant.PipelineId})(?![0-9])", RegexOptions.IgnoreCase);

    private static async Task<(HttpStatusCode Status, string Text)> ReadAsync(HttpClient client, string route, RbacAuditSeed.Tenant about)
    {
        var separator = Queries.TryGetValue(route, out var query) ? $"?{query(about)}&" : "?";
        using var response = await client.GetAsync($"/{route}{separator}pageSize=200", Ct);
        // A refusal repeats what the request named: only an answer can show a row.
        return (response.StatusCode, response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(Ct) : string.Empty);
    }

    private static async Task<RbacAuditSeed.Tenant> SeedEmptyOrganizationAsync(AetheusWebApplicationFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var marker = $"zz-empty-{Guid.NewGuid():N}";
        var organization = new Organization { Name = marker, Slug = marker[..20] };
        db.Organizations.Add(organization);
        await db.SaveChangesAsync(Ct);
        return new RbacAuditSeed.Tenant(organization.Id, 0, 0, 0, 0, 0, 0, 0, marker);
    }

    private static async Task<int> AdminIdAsync(AetheusWebApplicationFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Users.Where(user => user.UserRoles.Any(held => held.Role.Name == RoleNames.Admin))
            .OrderBy(user => user.Id).Select(user => user.Id).FirstAsync(Ct);
    }
}
