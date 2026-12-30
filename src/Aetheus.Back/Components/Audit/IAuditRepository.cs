// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Audit;

public interface IAuditRepository
{
    /// <summary>
    /// Runs <paramref name="append"/> (read the last hash, add the entry) while no other writer of any instance can
    /// append. Inside a transaction the chain stays held until that transaction ends; without one, the append gets
    /// its own. Changes still unsaved on the context are saved first, in the same transaction.
    /// </summary>
    Task<T> RunUnderChainLockAsync<T>(Func<Task<T>> append, CancellationToken ct = default);

    /// <summary>Only inside <see cref="RunUnderChainLockAsync"/>.</summary>
    Task AddAsync(AuditLog log, CancellationToken ct = default);
    Task<List<AuditLog>> GetPagedAsync(int skip, int take, string? search = null, string? action = null, string? entityType = null, int? entityId = null, DateTime? dateFrom = null, DateTime? dateTo = null, CancellationToken ct = default,
        string? sortBy = null, bool sortDescending = true, IReadOnlyList<GridFilter>? filters = null);
    Task<int> CountAsync(string? search = null, string? action = null, string? entityType = null, int? entityId = null, DateTime? dateFrom = null, DateTime? dateTo = null, CancellationToken ct = default,
        IReadOnlyList<GridFilter>? filters = null);
    Task<List<string>> GetDistinctActionsAsync(CancellationToken ct = default);
    Task<List<string>> GetDistinctEntityTypesAsync(CancellationToken ct = default);
    Task<string> GetLastHashAsync(CancellationToken ct = default);
    IAsyncEnumerable<AuditLog> StreamOrderedAsync();
    Task<HashSet<string>> GetRecentLoginIpsAsync(string username, int maxEntries, CancellationToken ct = default);
}
