// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Projects;

/// <summary>Runs the queued « Récupérer la place » requests, one at a time.</summary>
public interface IReclaimSpaceRunner
{
    /// <summary>Runs the oldest waiting request to its end, or ends it as failed when its table is not a purged one.
    /// False when there is nothing to run now: an empty queue, or pipeline runs in progress; true when there may be
    /// more.</summary>
    /// <remarks>Only one caller at a time, the leader backend: a request found « running » on entry was cut
    /// short.</remarks>
    Task<bool> RunNextAsync(CancellationToken ct);
}
