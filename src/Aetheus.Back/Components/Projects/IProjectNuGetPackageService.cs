// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Projects;

public interface IProjectNuGetPackageService
{
    /// <summary>Sets the package the project publishes (null or blank: none) and reads its version from nuget.org at once.
    /// False when the project does not exist.</summary>
    Task<bool> SetPackageAsync(int projectId, string? packageId, CancellationToken ct = default);

    /// <summary>Reads nuget.org again for every project that publishes a package and stores what it answered.</summary>
    Task RefreshAllAsync(CancellationToken ct = default);
}
