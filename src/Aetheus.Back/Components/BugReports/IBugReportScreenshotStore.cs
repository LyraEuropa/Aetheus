// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.BugReports;

/// <summary>The files of the bug report screenshots, kept under the artifact storage root in
/// <c>bug-reports/{projectId}/</c> so they live on the volume that is already persistent.</summary>
public interface IBugReportScreenshotStore
{
    /// <summary>Writes a validated PNG and returns its path relative to the storage root.</summary>
    Task<string> SaveAsync(int projectId, ReadOnlyMemory<byte> png, CancellationToken ct = default);

    /// <summary>The file, or null when it does not exist.</summary>
    Stream? Open(string relativePath);

    /// <summary>Removes one file; a missing file is not an error.</summary>
    void Delete(string relativePath);

    /// <summary>Removes every screenshot of a project (its deletion).</summary>
    void DeleteProject(int projectId);
}
