// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Linux.Collectors;
using Microsoft.Extensions.Logging;

namespace Aetheus.Agent.Core.Tests;

public sealed class LinuxMetricsCollectorTests
{
    [Fact]
    public void ParseCpuTimes_DoesNotCountGuestTimeTwice()
    {
        // user=50 (of which guest=50), idle=50, nice=20 (of which guest_nice=20): 50% busy, not 66.7%.
        var (idle, total) = LinuxMetricsCollector.ParseCpuTimes("cpu  50 20 0 50 0 0 0 0 50 20");

        Assert.Equal(50, idle);
        Assert.Equal(120, total);
    }

    // Recette R-21: a /proc read that fails used to report 0 %, 0 Mo, which the backend stored, charted and
    // alerted on as a real reading. It is now absent (null), and the failure is logged once per outage.
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<LogLevel> Levels { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Levels.Add(logLevel);
    }

    private static string[] Unreadable(string path) => throw new IOException($"{path} is unreadable");

    [Fact]
    public void Collect_WhenProcCannotBeRead_ReportsCpuAndMemoryAsAbsentNotZero()
    {
        var collector = new LinuxMetricsCollector(new CapturingLogger<LinuxMetricsCollector>(), Unreadable);

        var heartbeat = collector.Collect();

        Assert.Null(heartbeat.CpuPercent);
        Assert.Null(heartbeat.MemoryUsedMb);
        Assert.Null(heartbeat.MemoryTotalMb);
    }

    [Fact]
    public void Collect_WhenProcCannotBeRead_LogsEachFailureOnceNotAtEveryHeartbeat()
    {
        var logger = new CapturingLogger<LinuxMetricsCollector>();
        var collector = new LinuxMetricsCollector(logger, Unreadable);

        for (var beat = 0; beat < 5; beat++) collector.Collect();

        // CPU, memory used and total memory: three metrics, one warning each, whatever the beat count.
        Assert.Equal(3, logger.Levels.Count(level => level == LogLevel.Warning));
    }

    [Fact]
    public void Collect_ARealZeroStaysZero_AndTheFirstCpuSampleHasNoValueYet()
    {
        string[] Proc(string path) => path switch
        {
            "/proc/stat" => ["cpu  0 0 0 100 0 0 0 0"],
            "/proc/meminfo" => ["MemTotal:       8192000 kB", "MemAvailable:   8192000 kB"],
            _ => throw new IOException(path)
        };
        var collector = new LinuxMetricsCollector(new CapturingLogger<LinuxMetricsCollector>(), Proc);

        var first = collector.Collect();

        Assert.Null(first.CpuPercent); // no interval to measure on the first sample: no value, not 0 %
        Assert.Equal(0d, first.MemoryUsedMb); // every byte available: a measured 0 Mo, not an absent one
        Assert.Equal(8000d, first.MemoryTotalMb);
    }

    [Fact]
    public void ParseCpuTimes_CountsIowaitAsIdleAndStealInTotal()
    {
        var (idle, total) = LinuxMetricsCollector.ParseCpuTimes("cpu  10 1 2 30 4 5 6 7");

        Assert.Equal(34, idle);
        Assert.Equal(65, total);
    }
}
