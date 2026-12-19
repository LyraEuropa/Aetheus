// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.AppMonitoring;

/// <summary>What became of one relay heartbeat.</summary>
public enum RelayHeartbeatOutcome
{
    /// <summary>The heartbeat time of the app was updated.</summary>
    Recorded,

    /// <summary>A heartbeat was already recorded less than
    /// <see cref="AppWebAnalyticsRelayHeartbeatService.MinimumRecordIntervalSeconds"/> ago: nothing is written.</summary>
    Throttled,

    /// <summary>Web analytics is not enabled for the key's application: the heartbeat is not recorded.</summary>
    AnalyticsDisabled,

    /// <summary>The heartbeat names another application than the key's one: it is not recorded.</summary>
    ApplicationMismatch
}

public interface IAppWebAnalyticsRelayHeartbeatService
{
    /// <summary>Records that the web analytics relay of <paramref name="appId"/> (the application of the
    /// ingest key) is alive (O-14).</summary>
    Task<RelayHeartbeatOutcome> RecordAsync(
        int appId,
        AppWebAnalyticsRelayHeartbeatRequest heartbeat,
        CancellationToken ct = default);
}

/// <summary>Stores the last relay heartbeat of a monitored app (O-14): the site's relay sends one every five
/// minutes with the app's ingest key, so a healthy site nobody visits shows a measured zero instead of
/// "no data received". The key itself is authenticated by the caller (<see cref="IngestController"/>), the
/// request rate by the <c>otlp-ingest</c> policy; this service writes at most once per
/// <see cref="MinimumRecordIntervalSeconds"/> per app, so a flood with a valid key costs no more writes.</summary>
public sealed class AppWebAnalyticsRelayHeartbeatService(
    IAppMonitoringRepository apps,
    IAppTelemetryChangePublisher telemetryChanges,
    TimeProvider timeProvider) : IAppWebAnalyticsRelayHeartbeatService
{
    /// <summary>The shortest interval between two stored heartbeats of one app, in seconds.</summary>
    internal const int MinimumRecordIntervalSeconds = 60;

    public async Task<RelayHeartbeatOutcome> RecordAsync(
        int appId,
        AppWebAnalyticsRelayHeartbeatRequest heartbeat,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(heartbeat);
        if (heartbeat.ApplicationId != appId)
            return RelayHeartbeatOutcome.ApplicationMismatch;
        var app = await apps.GetAppForUpdateAsync(appId, ct).ConfigureAwait(false);
        if (app is null)
            return RelayHeartbeatOutcome.ApplicationMismatch;
        if (!app.AnalyticsEnabled)
            return RelayHeartbeatOutcome.AnalyticsDisabled;

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var previous = app.AnalyticsRelayHeartbeatAt;
        if (previous is { } last && last > now.AddSeconds(-MinimumRecordIntervalSeconds))
            return RelayHeartbeatOutcome.Throttled;

        app.AnalyticsRelayHeartbeatAt = now;
        await apps.SaveChangesAsync(ct).ConfigureAwait(false);
        // The open pages re-read the audience only when the heartbeat may change its state: the first one,
        // or the first after a silence longer than the window that keeps the count measured.
        if (previous is null || previous < now.AddMinutes(-OnlineAudience.RelayHeartbeatFreshMinutes))
            await telemetryChanges.PublishAsync(appId, ct).ConfigureAwait(false);
        return RelayHeartbeatOutcome.Recorded;
    }
}
