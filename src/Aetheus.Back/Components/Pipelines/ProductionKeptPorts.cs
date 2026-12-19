// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.PortAllocation;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// PLAN-001 line 59 (Portfolio, 2026-11-26): a port the library already holds with a value is kept, never moved, and is
/// recorded in the registry of the chosen server as the project's allocation, exactly as a freshly allocated one. Without
/// it the registry only saw the port listening ("Observed") and a later allocation for another project could hand it out.
/// A port another owner already holds is not taken from it: its entry says the port is not available on that server.
/// </summary>
internal static class ProductionKeptPorts
{
    public static async Task ClaimAsync(
        IPortAllocationService ports, int libraryId, int? serverId, IReadOnlyList<string> keys,
        List<ProductionAppliedEntryDto> entries, ILogger logger, CancellationToken ct)
    {
        if (serverId is not { } id || keys.Count == 0) return;
        foreach (var key in keys)
        {
            try
            {
                await ports.ClaimLibraryPortsAsync(libraryId, id, [key], ct).ConfigureAwait(false);
            }
            catch (ConflictException exception)
            {
                logger.LogWarning(exception, "{Key} of library {LibraryId} is held by another owner on server {ServerId}.", key, libraryId, id);
                var index = entries.FindIndex(entry => string.Equals(entry.Name, key, StringComparison.Ordinal));
                if (index >= 0) entries[index] = entries[index] with { Outcome = ProductionEntryOutcome.PortUnavailable };
            }
        }
    }
}
