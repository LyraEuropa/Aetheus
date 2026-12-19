// SPDX-License-Identifier: EUPL-1.2
using System.Threading.RateLimiting;

namespace Aetheus.Back.Components.BugReports;

/// <summary>
/// The per-key bound of the bug report endpoint (singleton). The named <c>bug-report-ingest</c> policy can only
/// partition by address, because it runs before the key is known; this one partitions by the key that
/// authenticated, so one noisy application cannot use the allowance of another. Idle partitions are released by
/// the limiter itself.
/// </summary>
public sealed class BugReportRateLimiter : IDisposable
{
    private readonly PartitionedRateLimiter<int> _limiter;

    public BugReportRateLimiter(IConfiguration configuration)
    {
        var permits = Math.Clamp(
            configuration.GetValue("BugReports:PermitsPerKeyPerMinute", BugReportConstants.PermitsPerKeyPerMinute), 1, 10_000);
        _limiter = PartitionedRateLimiter.Create<int, int>(keyId =>
            RateLimitPartition.GetFixedWindowLimiter(keyId, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permits,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
    }

    /// <summary>True when the key may send one more report in its current window.</summary>
    public bool TryAcquire(int keyId)
    {
        using var lease = _limiter.AttemptAcquire(keyId);
        return lease.IsAcquired;
    }

    public void Dispose() => _limiter.Dispose();
}
