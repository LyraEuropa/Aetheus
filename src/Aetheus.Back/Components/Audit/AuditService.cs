// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Configuration;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.Extensions.Caching.Memory;

namespace Aetheus.Back.Components.Audit;

public class AuditService(IAuditRepository repo, IHttpContextAccessor httpContextAccessor, IAuditChainService chainService, IMemoryCache cache, TimeProvider timeProvider, IAdminChangeNotifier? adminNotifier = null, IAuditActor? actor = null, ILogger<AuditService>? logger = null, IDbTransactionScope? transaction = null) : IAuditService
{
    private const int MaxChainRaceRetries = 3;

    public async Task LogAsync(string action, string entityType, int? entityId = null, string? details = null, CancellationToken ct = default)
    {
        // R-7: work moved off a request names the person captured in it (IAuditActor), not "system".
        var username = actor?.Username ?? httpContextAccessor.HttpContext?.User?.Identity?.Name ?? "system";

        async Task AppendAsync(CancellationToken token)
        {
            var id = await repo.RunUnderChainLockAsync(
                () => AppendToChainAsync(username, action, entityType, entityId, details, token), token).ConfigureAwait(false);
            await BroadcastAsync(id, token).ConfigureAwait(false);
        }

        // In a transaction the entry is written just before the commit: the chain is then the last lock taken, so it
        // cannot deadlock with the rows the transaction still has to write, and a long transaction does not hold it.
        if (transaction?.TryRunBeforeCommit(AppendAsync) == true) return;
        await AppendAsync(ct).ConfigureAwait(false);
    }

    private async Task<int> AppendToChainAsync(string username, string action, string entityType, int? entityId, string? details, CancellationToken ct)
    {
        // F-003: Timestamp is set here (AuditLog is exempted from the SaveChangesAsync hook)
        // and the hash is computed BEFORE the single insert, so the row is never UPDATEd -
        // compatible with the DB-level REVOKE UPDATE on AuditLogs (AuditLogAppendOnly).
        // F-014: the chain lock serializes the writers of every instance. The partial unique index on
        // PreviousHash still makes a fork impossible against a writer that does not take the lock (the
        // previous version, during a blue-green switch): the loser retries against the new chain head.
        for (var attempt = 0; ; attempt++)
        {
            var previousHash = await repo.GetLastHashAsync(ct).ConfigureAwait(false);

            var log = new AuditLog
            {
                Username = username,
                Action = action,
                EntityType = entityType,
                EntityId = entityId,
                Details = details,
                // Hashed as stored: PostgreSQL keeps microseconds (SITE-SEC-003).
                Timestamp = AuditChainService.ToStoredPrecision(timeProvider.GetUtcNow().UtcDateTime),
                PreviousHash = previousHash
            };
            log.Hash = chainService.ComputeHash(log, previousHash);

            try
            {
                await repo.AddAsync(log, ct).ConfigureAwait(false);
                return log.Id;
            }
            catch (DbUpdateException exception) when (attempt < MaxChainRaceRetries)
            {
                logger?.LogDebug(exception, "Audit chain append lost a race with another instance (attempt {Attempt}); retrying", attempt + 1);
            }
        }
    }

    /// <summary>Broadcasts new audit entries through the admin hub on a best-effort basis. Push
    /// failure cannot fail an audited action whose entry is already persisted.</summary>
    private async Task BroadcastAsync(int id, CancellationToken ct)
    {
        if (adminNotifier is null) return;
        try
        {
            await adminNotifier.BroadcastAsync(AdminEntities.AuditLog, id, EntityChangeOps.Created, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            System.Diagnostics.Trace.TraceWarning($"[Audit] live push failed: {exception.Message}");
        }
    }

    public async Task<PaginatedResult<AuditLogDto>> GetLogsPagedAsync(int page, int pageSize, string? search = null, string? action = null, string? entityType = null, int? entityId = null, DateTime? dateFrom = null, DateTime? dateTo = null, CancellationToken ct = default,
        string? sortBy = null, bool sortDescending = true, IReadOnlyList<GridFilter>? filters = null)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, PaginationRequest.MaxPageSize);
        var skip = (page - 1) * pageSize;
        var totalCount = await repo.CountAsync(search, action, entityType, entityId, dateFrom, dateTo, ct, filters).ConfigureAwait(false);
        var pageItems = await repo.GetPagedAsync(skip, pageSize, search, action, entityType, entityId, dateFrom, dateTo, ct,
            sortBy, sortDescending, filters).ConfigureAwait(false);

        var items = pageItems.Select(l => new AuditLogDto
        {
            Id = l.Id,
            Username = l.Username,
            Action = l.Action,
            EntityType = l.EntityType,
            EntityId = l.EntityId,
            Details = l.Details,
            Timestamp = l.Timestamp
        }).ToList();

        return new PaginatedResult<AuditLogDto>
        {
            Items = items,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        };
    }

    public async Task<List<string>> GetDistinctActionsAsync(CancellationToken ct = default)
    {
        return await cache.GetOrCreateAsync("audit:distinct:actions", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = BackendRuntimeDefaults.ReferenceDataCacheDuration;
            return await repo.GetDistinctActionsAsync(ct).ConfigureAwait(false);
        }).ConfigureAwait(false) ?? [];
    }

    public async Task<List<string>> GetDistinctEntityTypesAsync(CancellationToken ct = default) =>
        await cache.GetOrCreateAsync("audit:distinct:entityTypes", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = BackendRuntimeDefaults.ReferenceDataCacheDuration;
            return await repo.GetDistinctEntityTypesAsync(ct).ConfigureAwait(false);
        }).ConfigureAwait(false) ?? [];

    public async Task<HashSet<string>> GetRecentLoginIpsAsync(string username, int maxEntries, CancellationToken ct = default)
    {
        return await repo.GetRecentLoginIpsAsync(username, maxEntries, ct).ConfigureAwait(false);
    }
}
