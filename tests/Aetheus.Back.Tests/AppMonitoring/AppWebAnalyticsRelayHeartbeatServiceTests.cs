// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.AppMonitoring;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.AppMonitoring;

/// <summary>O-14: the relay heartbeat of an app is stored only for its own enabled web analytics, at most once
/// a minute, and makes the open pages re-read the audience when it may change its state.</summary>
public sealed class AppWebAnalyticsRelayHeartbeatServiceTests : IDisposable
{
    private readonly AppDbContext _db;
    private readonly IAppTelemetryChangePublisher _telemetryChanges = Substitute.For<IAppTelemetryChangePublisher>();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 28, 21, 0, 0, TimeSpan.Zero));
    private readonly AppWebAnalyticsRelayHeartbeatService _service;

    public AppWebAnalyticsRelayHeartbeatServiceTests()
    {
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        _db.MonitoredApps.AddRange(
            new MonitoredApp { Id = 1, ProjectId = 1, Name = "portfolio", Enabled = true, AnalyticsEnabled = true },
            new MonitoredApp { Id = 2, ProjectId = 1, Name = "no-analytics", Enabled = true, AnalyticsEnabled = false });
        _db.SaveChanges();
        _service = new AppWebAnalyticsRelayHeartbeatService(new AppMonitoringRepository(_db), _telemetryChanges, _time);
    }

    [Fact]
    public async Task Record_EnabledAnalytics_StoresTheHeartbeatTime_AndRefreshesTheOpenPages()
    {
        var outcome = await _service.RecordAsync(1, Heartbeat(1), TestContext.Current.CancellationToken);

        Assert.Equal(RelayHeartbeatOutcome.Recorded, outcome);
        Assert.Equal(_time.GetUtcNow().UtcDateTime, await HeartbeatAtAsync(1));
        await _telemetryChanges.Received(1).PublishAsync(1, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Record_ARepeatWithinTheMinimumInterval_WritesNothing()
    {
        await _service.RecordAsync(1, Heartbeat(1), TestContext.Current.CancellationToken);
        var first = await HeartbeatAtAsync(1);

        _time.Advance(TimeSpan.FromSeconds(AppWebAnalyticsRelayHeartbeatService.MinimumRecordIntervalSeconds - 1));
        var repeat = await _service.RecordAsync(1, Heartbeat(1), TestContext.Current.CancellationToken);

        Assert.Equal(RelayHeartbeatOutcome.Throttled, repeat);
        Assert.Equal(first, await HeartbeatAtAsync(1));

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(RelayHeartbeatOutcome.Recorded,
            await _service.RecordAsync(1, Heartbeat(1), TestContext.Current.CancellationToken));
        Assert.Equal(_time.GetUtcNow().UtcDateTime, await HeartbeatAtAsync(1));
    }

    [Fact]
    public async Task Record_ARegularHeartbeat_DoesNotRefreshTheOpenPagesAgain()
    {
        await _service.RecordAsync(1, Heartbeat(1), TestContext.Current.CancellationToken);
        _time.Advance(TimeSpan.FromMinutes(5));
        await _service.RecordAsync(1, Heartbeat(1), TestContext.Current.CancellationToken);

        // The second heartbeat keeps a measured state measured: one refresh, for the first one.
        await _telemetryChanges.Received(1).PublishAsync(1, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Record_AnalyticsDisabled_IsRefused_AndStoresNothing()
    {
        var outcome = await _service.RecordAsync(2, Heartbeat(2), TestContext.Current.CancellationToken);

        Assert.Equal(RelayHeartbeatOutcome.AnalyticsDisabled, outcome);
        Assert.Null(await HeartbeatAtAsync(2));
        await _telemetryChanges.DidNotReceiveWithAnyArgs().PublishAsync(default, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Record_AHeartbeatNamingAnotherApplication_IsRefused_AndStoresNothing()
    {
        var outcome = await _service.RecordAsync(1, Heartbeat(2), TestContext.Current.CancellationToken);

        Assert.Equal(RelayHeartbeatOutcome.ApplicationMismatch, outcome);
        Assert.Null(await HeartbeatAtAsync(1));
        Assert.Null(await HeartbeatAtAsync(2));
    }

    private static AppWebAnalyticsRelayHeartbeatRequest Heartbeat(int applicationId) =>
        new() { ApplicationId = applicationId };

    private async Task<DateTime?> HeartbeatAtAsync(int appId) =>
        await _db.MonitoredApps.AsNoTracking()
            .Where(app => app.Id == appId)
            .Select(app => app.AnalyticsRelayHeartbeatAt)
            .SingleAsync(TestContext.Current.CancellationToken);

    public void Dispose() => _db.Dispose();
}
