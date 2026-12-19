// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Telemetry;

/// <summary>Publish database bytes and largest-table bytes and estimated row counts from PostgreSQL
/// metadata without reading table contents. Export each measurement once, on its first collection,
/// rather than repeating unchanged values at every export.</summary>
public sealed class DatabaseSizeMetrics : BackgroundService
{
    public const string MeterName = "Aetheus.Telemetry.Database";
    public const string DatabaseSizeMetric = "aetheus.db.size";
    public const string TableSizeMetric = "aetheus.db.table.size";
    public const string TableRowsMetric = "aetheus.db.table.rows";
    public const string DatabaseAttribute = "db.namespace";
    public const string SchemaAttribute = "db.schema.name";
    public const string TableAttribute = "db.collection.name";

    private readonly DatabaseSizeOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Meter _meter = new(MeterName);
    private readonly object _gate = new();

    /// <summary>The meter of this instance: a listener tells its instruments from those of another instance under the same name.</summary>
    internal Meter Meter => _meter;
    private DatabaseSizeSnapshot? _snapshot;
    private long _version;
    private long _databaseExported;
    private long _tableSizeExported;
    private long _tableRowsExported;
    // Touched only by the measurement loop, one round at a time.
    private int _consecutiveFailures;
    private bool _failureWarned;

    public DatabaseSizeMetrics(DatabaseSizeOptions options, TimeProvider time, ILogger<DatabaseSizeMetrics>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _options = options;
        _time = time;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _meter.CreateObservableGauge(DatabaseSizeMetric, MeasureDatabase, "By",
            "Size of the database on disk.");
        _meter.CreateObservableGauge(TableSizeMetric, MeasureTableSizes, "By",
            "Size on disk of one of the largest tables, indexes and TOAST included.");
        _meter.CreateObservableGauge(TableRowsMetric, MeasureTableRows, "{row}",
            "Estimated row count of one of the largest tables (planner statistics).");
    }

    public override void Dispose()
    {
        _meter.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMinutes(_options.IntervalMinutes);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await MeasureAsync(stoppingToken).ConfigureAwait(false);
                LogRecovery();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                // Mandatory: a database that cannot be measured now (restart, network, permission) must
                // not stop the host nor the next measurements. No point is exported for this round.
                LogFailure(exception, interval);
            }
            await Task.Delay(interval, _time, stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>How many transient failures in a row make a warning. A single connection timeout that the next
    /// measurement recovers from is normal operation (Wordmorrow, 2026-11-29); three in a row (45 minutes at the
    /// default interval) mean the database stays out of reach.</summary>
    internal const int ConsecutiveFailuresBeforeWarning = 3;

    private void LogFailure(Exception exception, TimeSpan interval)
    {
        _consecutiveFailures++;
        if (IsTransient(exception) && _consecutiveFailures < ConsecutiveFailuresBeforeWarning)
        {
            _logger.LogInformation(
                "Database size measurement failed transiently ({Failures} in a row, warning at {Threshold}): {Reason}; next attempt in {Interval}",
                _consecutiveFailures, ConsecutiveFailuresBeforeWarning, exception.Message, interval);
            return;
        }
        _failureWarned = true;
        _logger.LogWarning(exception, "Database size measurement failed ({Failures} in a row); next attempt in {Interval}",
            _consecutiveFailures, interval);
    }

    private void LogRecovery()
    {
        if (_failureWarned)
            _logger.LogInformation("Database size measurement succeeded again after {Failures} failures", _consecutiveFailures);
        _consecutiveFailures = 0;
        _failureWarned = false;
    }

    /// <summary>A failure a later attempt may not meet again: the provider says so (Npgsql marks a connection
    /// timeout or a dropped connection <see cref="System.Data.Common.DbException.IsTransient"/>), or a timeout.
    /// Anything else (authentication, permission, a missing connection factory) is a warning at once.</summary>
    internal static bool IsTransient(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is System.Data.Common.DbException { IsTransient: true } or TimeoutException)
                return true;
        }
        return false;
    }

    /// <summary>Takes one measurement through the configured connection and publishes it.</summary>
    internal async Task MeasureAsync(CancellationToken ct)
    {
        var factory = _options.ConnectionFactory
                      ?? throw new InvalidOperationException("No connection factory is configured.");
        await using var connection = factory();
        await connection.OpenAsync(ct).ConfigureAwait(false);
        Publish(await DatabaseSizeQuery.ReadAsync(connection, _options.TopTables, ct).ConfigureAwait(false));
    }

    /// <summary>Makes <paramref name="snapshot"/> the measurement the gauges report at their next collection.</summary>
    internal void Publish(DatabaseSizeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_gate)
        {
            _snapshot = snapshot;
            _version++;
        }
    }

    internal IEnumerable<Measurement<long>> MeasureDatabase() =>
        TakeOnce(ref _databaseExported, snapshot =>
        [
            new Measurement<long>(snapshot.DatabaseBytes,
                new KeyValuePair<string, object?>(DatabaseAttribute, snapshot.DatabaseName))
        ]);

    internal IEnumerable<Measurement<long>> MeasureTableSizes() =>
        TakeOnce(ref _tableSizeExported, snapshot => snapshot.Tables
            .Select(table => new Measurement<long>(table.TotalBytes, TableTags(table))));

    internal IEnumerable<Measurement<long>> MeasureTableRows() =>
        TakeOnce(ref _tableRowsExported, snapshot => snapshot.Tables
            .Where(table => table.EstimatedRows is not null)
            .Select(table => new Measurement<long>(table.EstimatedRows!.Value, TableTags(table))));

    private static KeyValuePair<string, object?>[] TableTags(DatabaseTableSize table) =>
    [
        new(SchemaAttribute, table.Schema),
        new(TableAttribute, table.Name)
    ];

    /// <summary>The measurement, the first time one gauge is collected after it was taken; nothing otherwise.</summary>
    private List<Measurement<long>> TakeOnce(
        ref long exportedVersion, Func<DatabaseSizeSnapshot, IEnumerable<Measurement<long>>> measure)
    {
        lock (_gate)
        {
            if (_snapshot is null || exportedVersion == _version)
                return [];
            exportedVersion = _version;
            return measure(_snapshot).ToList();
        }
    }
}
