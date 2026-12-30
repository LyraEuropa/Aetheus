// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Shared.Components.Organizations;

namespace Aetheus.Front.Components.Shared;

/// <summary>
/// The object an address opens, when that object belongs to an organization (ORG25-1).
/// A new object page is added here, or its page shows an object of another organization without saying so
/// (<c>OrganizationObjectRouteTests</c> checks every routable page).
/// </summary>
/// <param name="Kind">What the page shows.</param>
/// <param name="Id">Its number.</param>
public sealed record OrganizationObjectRoute(OrganizationOwnedKind Kind, long Id)
{
    /// <summary>Prefix of the address, then the kind. The first match wins: the longer prefixes come first.</summary>
    private static readonly (string Prefix, OrganizationOwnedKind Kind)[] Routes =
    [
        ("pipelines/runs", OrganizationOwnedKind.PipelineRun),
        ("git-repositories/commits", OrganizationOwnedKind.GitCommit),
        ("git-repositories/branches", OrganizationOwnedKind.GitBranch),
        ("git/commits", OrganizationOwnedKind.GitCommit),
        ("git/branches", OrganizationOwnedKind.GitBranch),
        ("analysis/findings", OrganizationOwnedKind.AnalysisFinding),
        ("projects", OrganizationOwnedKind.Project),
        ("servers", OrganizationOwnedKind.Server),
        ("pipelines", OrganizationOwnedKind.Pipeline),
        ("templates", OrganizationOwnedKind.PipelineTemplate),
        ("environments", OrganizationOwnedKind.Environment),
        ("releases", OrganizationOwnedKind.Release),
        ("vaults", OrganizationOwnedKind.Vault),
        ("variable-libraries", OrganizationOwnedKind.VariableLibrary),
        ("git-repositories", OrganizationOwnedKind.GitRepository),
        ("ai-tasks", OrganizationOwnedKind.AiTask),
        ("alerts", OrganizationOwnedKind.Alert),
        ("artifacts", OrganizationOwnedKind.Artifact)
    ];

    /// <summary>The object of <paramref name="relativeUri"/> (without the site's base), null on any other page.</summary>
    public static OrganizationObjectRoute? Resolve(string relativeUri)
    {
        ArgumentNullException.ThrowIfNull(relativeUri);
        var path = relativeUri.Split('?', '#')[0].Trim('/');
        foreach (var (prefix, kind) in Routes)
        {
            if (!path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)) continue;
            var segment = path[(prefix.Length + 1)..].Split('/')[0];
            if (long.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
                return new OrganizationObjectRoute(kind, id);
        }
        return null;
    }
}
