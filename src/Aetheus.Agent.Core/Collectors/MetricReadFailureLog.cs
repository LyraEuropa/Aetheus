// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;

namespace Aetheus.Agent.Core.Collectors;

/// <summary>
/// Says once that a server metric could not be read. A reading that fails every heartbeat would
/// otherwise flood the log at the heartbeat cadence: the failure is logged at Warning when the metric
/// goes from readable to unreadable, and the recovery at Information when it reads again. The caller
/// reports the metric as absent (null), never as 0.
/// </summary>
public sealed class MetricReadFailureLog(ILogger logger)
{
    private readonly ConcurrentDictionary<string, byte> _failing = new(StringComparer.Ordinal);

    /// <summary>Records that <paramref name="metric"/> could not be read and returns null, the value to report.</summary>
    public double? Failed(string metric, string reason, Exception? exception = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(metric);
        if (_failing.TryAdd(metric, 0))
            logger.LogWarning(exception, "Cannot read {Metric}: {Reason}; the metric is reported as absent until it reads again", metric, reason);
        return null;
    }

    /// <summary>Records that <paramref name="metric"/> was read, and returns <paramref name="value"/> unchanged.</summary>
    public double? Succeeded(string metric, double? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(metric);
        if (_failing.TryRemove(metric, out _))
            logger.LogInformation("{Metric} reads again", metric);
        return value;
    }
}
