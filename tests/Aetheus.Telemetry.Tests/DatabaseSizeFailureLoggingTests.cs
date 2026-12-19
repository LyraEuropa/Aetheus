// SPDX-License-Identifier: EUPL-1.2
using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace Aetheus.Telemetry.Tests;

/// <summary>A transient failure of one measurement (a connection timeout, seen in Wordmorrow on 2026-11-29) is
/// normal operation and is not a warning; a failure that persists, or one that no retry can cure, is.</summary>
public sealed class DatabaseSizeFailureLoggingTests
{
    [Fact]
    public async Task OneTransientFailure_ThatTheNextMeasurementRecoversFrom_IsNeverAWarning()
    {
        var logger = new RecordingLogger();
        var connections = new ScriptedConnections(Transient, Success);
        var time = new ManualTime();
        using var metrics = new DatabaseSizeMetrics(Options(connections), time, logger);

        await metrics.StartAsync(TestContext.Current.CancellationToken);
        await connections.WaitForAttemptAsync(1);
        await logger.WaitForAsync(1);
        time.Fire();
        await connections.WaitForAttemptAsync(2);
        time.WaitForPendingTimer();
        await metrics.StopAsync(TestContext.Current.CancellationToken);

        Assert.DoesNotContain(logger.Entries, entry => entry.Level >= LogLevel.Warning);
        var failure = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Information, failure.Level);
    }

    [Fact]
    public async Task TransientFailures_BecomeAWarning_OnlyAtTheThirdInARow_AndTheRecoveryIsSaid()
    {
        var logger = new RecordingLogger();
        var connections = new ScriptedConnections(Transient, Transient, Transient, Transient, Success);
        var time = new ManualTime();
        using var metrics = new DatabaseSizeMetrics(Options(connections), time, logger);

        await metrics.StartAsync(TestContext.Current.CancellationToken);
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            await connections.WaitForAttemptAsync(attempt);
            time.WaitForPendingTimer();
            if (attempt < 5) time.Fire();
        }
        await metrics.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(
            [LogLevel.Information, LogLevel.Information, LogLevel.Warning, LogLevel.Warning, LogLevel.Information],
            logger.Entries.Select(entry => entry.Level));
        Assert.Equal(3, DatabaseSizeMetrics.ConsecutiveFailuresBeforeWarning);
    }

    [Fact]
    public void ATimeout_WrappedByTheProvider_IsTransient_AnAuthenticationFailureIsNot()
    {
        // Npgsql's "Exception while connecting" carries the TimeoutException that caused it.
        Assert.True(DatabaseSizeMetrics.IsTransient(new InvalidOperationException("Exception while connecting", new TimeoutException())));
        Assert.True(DatabaseSizeMetrics.IsTransient(new FakeDbException("timeout", transient: true)));
        Assert.False(DatabaseSizeMetrics.IsTransient(new FakeDbException("password authentication failed", transient: false)));
        Assert.False(DatabaseSizeMetrics.IsTransient(new InvalidOperationException("No connection factory is configured.")));
    }

    [Fact]
    public async Task AFailureNoRetryCanCure_IsAWarningAtOnce()
    {
        var logger = new RecordingLogger();
        var connections = new ScriptedConnections(Permanent);
        var time = new ManualTime();
        using var metrics = new DatabaseSizeMetrics(Options(connections), time, logger);

        await metrics.StartAsync(TestContext.Current.CancellationToken);
        await connections.WaitForAttemptAsync(1);
        time.WaitForPendingTimer();
        await metrics.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(LogLevel.Warning, Assert.Single(logger.Entries).Level);
    }

    private const string Transient = "transient";
    private const string Permanent = "permanent";
    private const string Success = "success";

    private static DatabaseSizeOptions Options(ScriptedConnections connections) =>
        new DatabaseSizeOptions { IntervalMinutes = 5 }.UsePostgreSql(connections.Next);

    /// <summary>Hands out one connection per measurement, each opening as the script says.</summary>
    private sealed class ScriptedConnections(params string[] script)
    {
        private int _attempts;

        public DbConnection Next()
        {
            var attempt = Interlocked.Increment(ref _attempts);
            return new ScriptedConnection(script[Math.Min(attempt, script.Length) - 1]);
        }

        public Task WaitForAttemptAsync(int attempt) =>
            Task.Run(() => Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref _attempts) >= attempt, TimeSpan.FromSeconds(10))),
                TestContext.Current.CancellationToken);
    }

    private sealed class FakeDbException(string message, bool transient) : DbException(message)
    {
        public override bool IsTransient => transient;
    }

    private sealed class ScriptedConnection(string outcome) : DbConnection
    {
        private ConnectionState _state = ConnectionState.Closed;

        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "app";
        public override string DataSource => "fake";
        public override string ServerVersion => "18";
        public override ConnectionState State => _state;

        public override void Open() => throw new NotSupportedException();

        public override Task OpenAsync(CancellationToken cancellationToken) => outcome switch
        {
            Transient => Task.FromException(new FakeDbException("Exception while connecting", transient: true)),
            Permanent => Task.FromException(new FakeDbException("password authentication failed", transient: false)),
            _ => OpenNow()
        };

        private Task OpenNow()
        {
            _state = ConnectionState.Open;
            return Task.CompletedTask;
        }

        public override void Close() => _state = ConnectionState.Closed;
        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new CatalogCommand();
    }

    /// <summary>Answers the two catalog statements with one database row and no table.</summary>
    private sealed class CatalogCommand : DbCommand
    {
        private readonly ParameterList _parameters = new();

        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection => _parameters;
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }
        public override int ExecuteNonQuery() => throw new NotSupportedException();
        public override object ExecuteScalar() => throw new NotSupportedException();
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new Parameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            var table = new DataTable();
            if (CommandText == DatabaseSizeQuery.DatabaseStatement)
            {
                table.Columns.Add("name", typeof(string));
                table.Columns.Add("bytes", typeof(long));
                table.Rows.Add("app", 8192L);
            }
            else
            {
                table.Columns.Add("schema", typeof(string));
                table.Columns.Add("name", typeof(string));
                table.Columns.Add("bytes", typeof(long));
                table.Columns.Add("rows", typeof(double));
            }
            return table.CreateDataReader();
        }
    }

    private sealed class Parameter : DbParameter
    {
        public override DbType DbType { get; set; }
        public override ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }
        [AllowNull]
        public override string ParameterName { get; set; } = string.Empty;
        public override int Size { get; set; }
        [AllowNull]
        public override string SourceColumn { get; set; } = string.Empty;
        public override bool SourceColumnNullMapping { get; set; }
        public override object? Value { get; set; }
        public override void ResetDbType() { }
    }

    private sealed class ParameterList : DbParameterCollection
    {
        private readonly List<object> _items = [];

        public override int Count => _items.Count;
        public override object SyncRoot => _items;
        public override int Add(object value)
        {
            _items.Add(value);
            return _items.Count - 1;
        }
        public override void AddRange(Array values)
        {
            foreach (var value in values) _items.Add(value);
        }
        public override void Clear() => _items.Clear();
        public override bool Contains(object value) => _items.Contains(value);
        public override bool Contains(string value) => _items.OfType<DbParameter>().Any(p => p.ParameterName == value);
        public override void CopyTo(Array array, int index) => ((ICollection)_items).CopyTo(array, index);
        public override IEnumerator GetEnumerator() => _items.GetEnumerator();
        public override int IndexOf(object value) => _items.IndexOf(value);
        public override int IndexOf(string parameterName) => _items.FindIndex(p => ((DbParameter)p).ParameterName == parameterName);
        public override void Insert(int index, object value) => _items.Insert(index, value);
        public override void Remove(object value) => _items.Remove(value);
        public override void RemoveAt(int index) => _items.RemoveAt(index);
        public override void RemoveAt(string parameterName) => _items.RemoveAt(IndexOf(parameterName));
        protected override DbParameter GetParameter(int index) => (DbParameter)_items[index];
        protected override DbParameter GetParameter(string parameterName) => (DbParameter)_items[IndexOf(parameterName)];
        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;
        protected override void SetParameter(string parameterName, DbParameter value) => _items[IndexOf(parameterName)] = value;
    }

    /// <summary>A clock whose timers fire only when the test says so: one measurement round per <see cref="Fire"/>.</summary>
    private sealed class ManualTime : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<(TimerCallback Callback, object? State)> _pending = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate) _pending.Add((callback, state));
            return new InertTimer();
        }

        public void WaitForPendingTimer() =>
            Assert.True(SpinWait.SpinUntil(() => { lock (_gate) return _pending.Count > 0; }, TimeSpan.FromSeconds(10)));

        public void Fire()
        {
            WaitForPendingTimer();
            (TimerCallback Callback, object? State)[] due;
            lock (_gate)
            {
                due = [.. _pending];
                _pending.Clear();
            }
            foreach (var (callback, state) in due) callback(state);
        }

        private sealed class InertTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed record LogEntry(LogLevel Level, string Message);

    private sealed class RecordingLogger : ILogger<DatabaseSizeMetrics>
    {
        private readonly Lock _gate = new();
        private readonly List<LogEntry> _entries = [];

        public IReadOnlyList<LogEntry> Entries
        {
            get { lock (_gate) return [.. _entries]; }
        }

        public Task WaitForAsync(int count) =>
            Task.Run(() => Assert.True(SpinWait.SpinUntil(() => Entries.Count >= count, TimeSpan.FromSeconds(10))),
                TestContext.Current.CancellationToken);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_gate) _entries.Add(new LogEntry(logLevel, formatter(state, exception)));
        }
    }
}
