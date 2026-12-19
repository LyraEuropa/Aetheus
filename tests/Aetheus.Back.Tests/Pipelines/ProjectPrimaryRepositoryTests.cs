// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Git;
using Aetheus.Back.Components.Pipelines;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>Q12 (2026-11-28): the primary repository of a project is the one it declares, even when that one is the
/// mirror of an external repository. Production: the OmniEurope project (30) holds the OmniEurope.Blazor mirror (28,
/// its declared source) and omnieurope-mcp (45); pipeline oe-ci ran on omnieurope-mcp.</summary>
public sealed class ProjectPrimaryRepositoryTests
{
    [Fact]
    public void TheDeclaredMirror_StaysPrimary_BesideALaterInternalRepository()
    {
        GitLightRepoDto[] repositories =
        [
            new() { Id = 45, ProjectId = 30, Slug = "omnieurope-mcp", Name = "omnieurope-mcp" },
            new() { Id = 28, ProjectId = 30, Slug = "omnieurope-blazor", Name = "OmniEurope.Blazor", IsExternalMirror = true }
        ];

        Assert.Equal(28, ProjectPrimaryRepository.Select(repositories)?.Id);
    }

    [Fact]
    public void AProjectWithoutMirror_KeepsItsFirstRepository()
    {
        GitLightRepoDto[] repositories =
        [
            new() { Id = 20, ProjectId = 1, Slug = "second", Name = "Second" },
            new() { Id = 10, ProjectId = 1, Slug = "first", Name = "First" }
        ];

        Assert.Equal(10, ProjectPrimaryRepository.Select(repositories)?.Id);
    }

    [Fact]
    public void AnAdditionalSourceAndTheConfigurationRepository_AreNeverPrimary()
    {
        GitLightRepoDto[] repositories =
        [
            new() { Id = 1, ProjectId = 1, Slug = "public", Name = "Public", IsExternalMirror = true, IsAdditionalSource = true },
            new() { Id = 2, ProjectId = 1, Slug = "config", Name = "Config", IsConfiguration = true },
            new() { Id = 3, ProjectId = 1, Slug = "app", Name = "App" }
        ];

        Assert.Equal(3, ProjectPrimaryRepository.Select(repositories)?.Id);
        Assert.Null(ProjectPrimaryRepository.Select(repositories.Where(repository => repository.Id != 3)));
    }
}
