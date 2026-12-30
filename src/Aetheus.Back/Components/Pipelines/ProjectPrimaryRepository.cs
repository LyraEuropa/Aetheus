// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>Q12 (2026-11-27, option 3): the repository a pipeline that names none reads, and the one whose pushes
/// run it. A project's candidate repositories are those that are neither an additional source attached beside the
/// project's repository nor its configuration repository. Among them, the repository the project declares as its
/// source wins: the hosted one it kept when it left its external repository (DET-29,
/// <see cref="GitLightRepoDto.IsChosenSource"/>), else the mirror of the external repository the project is attached to (its connection is the project's
/// <c>GitConnectionId</c>, which is exactly what <see cref="GitLightRepoDto.IsAdditionalSource"/> being false means
/// for a mirror). Without either, the first repository created (lowest id) is the primary one, as before.
/// Adding a second repository to a project (omnieurope-mcp beside the LyraEuropa.Blazor mirror) therefore leaves the
/// pipelines that existed before it on the repository they always read. Every reader of the default (definition,
/// configuration, workspace, write, push trigger) goes through this one rule, so the definition and the checkout
/// never diverge; the definition and write paths then refuse a mirror primary (decision 2026-11-10, R-12) instead of
/// falling back to another repository.</summary>
internal static class ProjectPrimaryRepository
{
    /// <summary>Whether <paramref name="repository"/> can be the project's primary repository.</summary>
    internal static bool IsCandidate(GitLightRepoDto repository) =>
        !repository.IsAdditionalSource && !repository.IsConfiguration;

    /// <summary>The project's primary repository among <paramref name="repositories"/>, null when none is a
    /// candidate.</summary>
    internal static GitLightRepoDto? Select(IEnumerable<GitLightRepoDto> repositories)
    {
        var candidates = repositories.Where(IsCandidate).ToList();
        return candidates.Find(repository => repository.IsChosenSource)
               ?? candidates.Where(repository => repository.IsExternalMirror).MinBy(repository => repository.Id)
               ?? candidates.MinBy(repository => repository.Id);
    }
}
