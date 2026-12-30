// SPDX-License-Identifier: EUPL-1.2
using System.Reflection;
using System.Text.RegularExpressions;
using Aetheus.Front.Layout;
using Aetheus.Shared.Components.Organizations;
using Microsoft.AspNetCore.Components;

namespace Aetheus.Front.Tests.Architecture;

/// <summary>
/// ORG25-1, the guard of the object pages: every page opened by an identifier either names the organization's object it
/// shows, so the site can say when it is another organization's, or is listed here with the reason why it has none.
/// </summary>
public sealed partial class OrganizationObjectRouteTests
{
    /// <summary>The pages of an identifier that belongs to no organization.</summary>
    private static readonly Dictionary<string, string> WithoutOwner = new(StringComparer.Ordinal)
    {
        ["/admin/cve-sources/{FeedKey}"] = "a public vulnerability source, the same for the whole platform",
        ["/admin/organizations/{Id:int}"] = "an organization itself, administered by its own rights",
        ["/admin/organizations/{Id:int}/edit"] = "an organization itself, administered by its own rights",
        ["/admin/roles/{Id:int}"] = "a role of the platform or of the organizations administered, on the administration page",
        ["/admin/users/{Id:int}"] = "a person, who may belong to several organizations",
        ["/users/{Id:int}"] = "a person, who may belong to several organizations",
        ["/analysis/cve-watch/runs/{Id:int}"] = "a run of the platform's vulnerability watch, whose rows follow the rights",
        ["/dashboards/{Id:int}"] = "a dashboard of the user, whose widgets follow the organization chosen",
        ["/dashboard/{Table}"] = "a table of the dashboard, not an object",
        ["/help/{PageKey}"] = "a help page",
        ["/settings/{Tab}"] = "a tab of the site's settings",
        ["/tasks/{TaskKey}"] = "a task named by a text key, whose reading follows the rights"
    };

    [GeneratedRegex(@"\{[^}]+\}")]
    private static partial Regex Parameter();

    [Fact]
    public void EveryPageOpenedByAnIdentifier_NamesItsObject_OrSaysWhyItHasNone()
    {
        var routes = typeof(MainLayout).Assembly.GetTypes()
            .SelectMany(type => type.GetCustomAttributes<RouteAttribute>())
            .Select(route => route.Template)
            .Where(template => template.Contains('{', StringComparison.Ordinal))
            .ToList();

        Assert.True(routes.Count > 50, "The scan of the pages is unexpectedly small.");
        var unnamed = routes.Where(route => OrganizationObjectRoute.Resolve(Parameter().Replace(route, "7")) is null).Distinct();
        Assert.Equal(WithoutOwner.Keys.Order(StringComparer.Ordinal), unnamed.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("projects/7/pipelines?page=2", OrganizationOwnedKind.Project)]
    [InlineData("pipelines/runs/7/approvals/9", OrganizationOwnedKind.PipelineRun)]
    [InlineData("git-repositories/commits/7", OrganizationOwnedKind.GitCommit)]
    [InlineData("git-repositories/7/commits/abc", OrganizationOwnedKind.GitRepository)]
    [InlineData("servers/7#top", OrganizationOwnedKind.Server)]
    public void AnAddress_GivesItsObject(string address, OrganizationOwnedKind kind) =>
        Assert.Equal(new OrganizationObjectRoute(kind, 7), OrganizationObjectRoute.Resolve(address));

    [Theory]
    [InlineData("")]
    [InlineData("projects")]
    [InlineData("projects/new")]
    [InlineData("projects/0")]
    [InlineData("pipelines/schedule")]
    public void AListOrACreationPage_HasNoObject(string address) => Assert.Null(OrganizationObjectRoute.Resolve(address));
}
