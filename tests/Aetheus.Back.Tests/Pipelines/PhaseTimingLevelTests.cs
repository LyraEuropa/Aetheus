// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Aetheus.Back.Tests;

/// <summary>R-17 and O-18 (e): an abnormally slow preparation or launch reaches the file log the UI reads (Warning);
/// one slowed by the nightly load (1.5 to a few seconds) stays Information, a running application writing no warning
/// in normal operation.</summary>
public sealed class PhaseTimingLevelTests
{
    private static IConfiguration Config(string? thresholdMs = null) => new ConfigurationBuilder()
        .AddInMemoryCollection(thresholdMs is null
            ? []
            : new Dictionary<string, string?> { ["SlowRequestDiagnostics:Threshold"] = thresholdMs })
        .Build();

    private static PhaseTiming After(TimeSpan elapsed)
    {
        var clock = new FakeTimeProvider();
        var timing = new PhaseTiming(clock);
        clock.Advance(elapsed);
        timing.Mark("phase");
        return timing;
    }

    /// <summary>O-18 (e): production 2026-12-05, "Launch timing of run ..." warnings from 01:07 to 01:38 during the
    /// nightly runs, for launches of a few seconds.</summary>
    [Theory]
    [InlineData(1500)]
    [InlineData(4000)]
    [InlineData(9999)]
    public void O18_A_launch_slowed_by_the_load_logs_information(int milliseconds) =>
        Assert.Equal(LogLevel.Information, After(TimeSpan.FromMilliseconds(milliseconds)).LevelFor(Config()));

    [Fact]
    public void O18_A_launch_past_the_anomaly_bound_logs_a_warning() =>
        Assert.Equal(LogLevel.Warning, After(TimeSpan.FromSeconds(10)).LevelFor(Config()));

    [Fact]
    public void O18_A_lower_configured_threshold_does_not_bring_the_warning_back() =>
        Assert.Equal(LogLevel.Information, After(TimeSpan.FromSeconds(1)).LevelFor(Config("00:00:00.500")));

    [Fact]
    public void A_higher_configured_threshold_raises_the_warning_bound() =>
        Assert.Equal(LogLevel.Information, After(TimeSpan.FromSeconds(15)).LevelFor(Config("00:00:20")));

    [Fact]
    public void An_operation_under_the_default_threshold_logs_information() =>
        Assert.Equal(LogLevel.Information, After(TimeSpan.FromMilliseconds(1499)).LevelFor(Config()));

    [Fact]
    public void A_disabled_threshold_never_warns() =>
        Assert.Equal(LogLevel.Information, After(TimeSpan.FromMinutes(5)).LevelFor(Config("00:00:00")));
}
