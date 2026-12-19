// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Projects;

/// <summary>The read-only project status API (<c>GET /api/projects/status</c>, <c>GET /api/projects/{id}/status</c>).
/// Authorization is the caller's: the controller passes the projects the caller may read.</summary>
public interface IProjectStatusService
{
    /// <summary>The status of every project of <paramref name="readableProjectIds"/> (null: every project), by name.</summary>
    Task<IReadOnlyList<ProjectStatusSnapshotDto>> GetStatusesAsync(
        IReadOnlyCollection<int>? readableProjectIds, int? runs, CancellationToken ct = default);

    /// <summary>The status of one project; null when it does not exist.</summary>
    Task<ProjectStatusSnapshotDto?> GetStatusAsync(int projectId, int? runs, CancellationToken ct = default);
}
