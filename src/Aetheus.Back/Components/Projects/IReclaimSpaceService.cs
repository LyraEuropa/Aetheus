// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Projects;

/// <summary>« Récupérer la place », an administrator action, never asked on its own.</summary>
public interface IReclaimSpaceService
{
    Task<ReclaimSpaceStatusDto> GetStatusAsync(CancellationToken ct = default);

    /// <summary>Puts the <c>VACUUM FULL</c> of one purged table in the queue: 400 for a table that is not purged by
    /// the data retention. A table already waiting or running is not queued a second time.</summary>
    Task<ReclaimSpaceRequestResultDto> RequestAsync(string table, string requestedBy, CancellationToken ct = default);

    /// <summary>Takes a waiting request out of the queue: 404 when it is not in it, 409 once it has started.</summary>
    Task RemoveAsync(Guid id, CancellationToken ct = default);
}
