// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Shared;

/// <summary>What the "online" counter of an application or a project can honestly say (R-13, R-23). The
/// counter is the number of distinct telemetry visitors seen in the last five minutes; this state says
/// whether that number was measured at all, so a zero is never shown when nothing is known.</summary>
public enum OnlineAudienceState
{
    /// <summary>Web analytics is not enabled: there is no counter to show.</summary>
    Unavailable = 0,

    /// <summary>Web analytics is enabled and the collection delivered before, but nothing arrived within the
    /// collection horizon (<see cref="OnlineAudience.CollectionHorizonHours"/>): the collection may be broken,
    /// so the count is not a measured zero.</summary>
    Waiting = 1,

    /// <summary>The count was measured: visitors are present, the site relay sent a heartbeat recently, or the collection delivered within the
    /// collection horizon and none of the visitors is live now (a real zero).</summary>
    Measured = 2,

    /// <summary>Web analytics is enabled but not a single audience event was ever received from the
    /// application: the measurement is not installed or its events never reach Aetheus.</summary>
    NoDataReceived = 3
}

/// <summary>The rule that turns an active-visitor count and the last ingestion time of one application
/// into an <see cref="OnlineAudienceState"/>.</summary>
public static class OnlineAudience
{
    /// <summary>The window of the "online" counter, in minutes (distinct visitors seen in it).</summary>
    public const int WindowMinutes = 5;

    /// <summary>How long a collection that delivered stays trusted, in hours. The browser module sends a
    /// heartbeat while a page is visible, so an empty five-minute window only means nobody has the site
    /// open: a site visited a few times a day shows a measured zero between visits instead of "waiting for
    /// data" (2026-11-26, Supervision in production). Past this horizon the silence may be a broken
    /// collection, and the zero is no longer claimed.</summary>
    public const int CollectionHorizonHours = 24;

    /// <summary>How long a relay heartbeat keeps the count measured, in minutes (O-14). The relay of the
    /// <c>Aetheus.WebAnalytics</c> package (1.4.0 or later) signs in every five minutes with its ingest key,
    /// so this window tolerates two missed heartbeats before the silence counts again.</summary>
    public const int RelayHeartbeatFreshMinutes = 15;

    /// <summary>Visitors seen in the window, a relay heartbeat within <see cref="RelayHeartbeatFreshMinutes"/>
    /// (O-14: the site's relay is alive, nobody visited it), or an ingestion within the collection horizon mean
    /// a measured count; an enabled application that never delivered has received no data; one whose last
    /// ingestion is older than the horizon is waiting for data. A relay without heartbeat (package before
    /// 1.4.0) passes null and keeps the event-only rule. <paramref name="windowStartUtc"/> is the start of the
    /// five-minute window (now minus <see cref="WindowMinutes"/>), the horizon and the heartbeat window are
    /// counted from the same now.</summary>
    public static OnlineAudienceState Resolve(
        bool analyticsEnabled, int activeVisitors, DateTime? lastIngestUtc, DateTime windowStartUtc,
        DateTime? lastRelayHeartbeatUtc = null)
    {
        if (!analyticsEnabled) return OnlineAudienceState.Unavailable;
        if (activeVisitors > 0) return OnlineAudienceState.Measured;
        var nowUtc = windowStartUtc.AddMinutes(WindowMinutes);
        if (lastRelayHeartbeatUtc is { } heartbeat && heartbeat >= nowUtc.AddMinutes(-RelayHeartbeatFreshMinutes))
            return OnlineAudienceState.Measured;
        if (lastIngestUtc is not { } lastIngest) return OnlineAudienceState.NoDataReceived;
        return lastIngest >= nowUtc.AddHours(-CollectionHorizonHours)
            ? OnlineAudienceState.Measured
            : OnlineAudienceState.Waiting;
    }

    /// <summary>The state of several applications counted together: measured as soon as one is, then
    /// waiting when one is, then no data received when one is, unavailable when none measures its audience.</summary>
    public static OnlineAudienceState Combine(IEnumerable<OnlineAudienceState> states)
    {
        var combined = OnlineAudienceState.Unavailable;
        foreach (var state in states)
        {
            if (state == OnlineAudienceState.Measured) return state;
            if (state == OnlineAudienceState.Waiting) combined = state;
            else if (state == OnlineAudienceState.NoDataReceived && combined == OnlineAudienceState.Unavailable) combined = state;
        }
        return combined;
    }
}
