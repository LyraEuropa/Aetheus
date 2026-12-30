// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Services;
using Npgsql;

namespace Aetheus.Back.Components.Git;

/// <summary>The gate over the named PostgreSQL lock of ADR-029.</summary>
public sealed class ExternalMirrorGate(IPostgresLeaderLease lease) : IExternalMirrorGate
{
    /// <summary>One wait for the lock ends with the database command's timeout (30 seconds by default); it is taken again this
    /// many times, about as long as the longest git command may hold it (<c>GitLongRunningTimeout</c>).</summary>
    internal const int MaxWaits = 20;

    public async Task<T> RunAsync<T>(int projectId, Func<CancellationToken, Task<T>> operation, CancellationToken ct = default)
    {
        for (var wait = 1; ; wait++)
        {
            var entered = false;
            try
            {
                return await lease.RunSerializedWhenAsync(
                    serialize: true, $"aetheus:external-mirror:{projectId}",
                    async token =>
                    {
                        entered = true;
                        return await operation(token).ConfigureAwait(false);
                    }, ct).ConfigureAwait(false);
            }
            catch (NpgsqlException exception) when (!entered && exception.InnerException is TimeoutException)
            {
                if (wait == MaxWaits)
                    throw new ConflictException(
                        "Another operation on this project's external repository is still running. Nothing changed: try again once it has ended.");
            }
        }
    }
}
