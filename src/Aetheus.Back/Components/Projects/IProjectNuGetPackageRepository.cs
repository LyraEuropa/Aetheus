// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Projects;

/// <summary>A project and the package it publishes on nuget.org.</summary>
public sealed record PublishedProjectPackage(int ProjectId, string PackageId);

public interface IProjectNuGetPackageRepository
{
    /// <summary>The project, read only; null when it does not exist.</summary>
    Task<Project?> GetAsync(int projectId, CancellationToken ct = default);

    /// <summary>The projects that publish a package on nuget.org.</summary>
    Task<List<PublishedProjectPackage>> GetPublishingProjectsAsync(CancellationToken ct = default);

    /// <summary>Names another package (null: none) and forgets what was read about the former one, in one statement.</summary>
    Task ChangePackageAsync(int projectId, string? packageId, DateTime at, CancellationToken ct = default);

    /// <summary>Stores what nuget.org answered about <paramref name="packageId"/>, in one statement that touches nothing when the
    /// project names another package by then.</summary>
    Task StoreReadingAsync(int projectId, string packageId, string? version, NuGetVersionState state, DateTime at, CancellationToken ct = default);

    /// <summary>Says that nuget.org did not answer about <paramref name="packageId"/>: the version read before stays, with its
    /// date. Touches nothing when the project names another package by then.</summary>
    Task MarkUnreachableAsync(int projectId, string packageId, CancellationToken ct = default);
}
