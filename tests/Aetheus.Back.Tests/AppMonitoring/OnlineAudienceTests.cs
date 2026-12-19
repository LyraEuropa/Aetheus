// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Tests.AppMonitoring;

/// <summary>R-13/R-23: the rule that keeps a zero from being shown when nothing is known, without calling
/// "waiting for data" an application that merely has nobody on it right now (2026-11-26).</summary>
public sealed class OnlineAudienceTests
{
    private static readonly DateTime WindowStart = new(2026, 11, 5, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = WindowStart.AddMinutes(OnlineAudience.WindowMinutes);

    [Fact]
    public void Resolve_AnalyticsOff_IsUnavailable_WhateverElseIsKnown()
    {
        Assert.Equal(OnlineAudienceState.Unavailable,
            OnlineAudience.Resolve(false, 4, WindowStart.AddMinutes(1), WindowStart));
    }

    [Fact]
    public void Resolve_NothingEverIngested_IsNoDataReceived_NotWaiting()
    {
        Assert.Equal(OnlineAudienceState.NoDataReceived, OnlineAudience.Resolve(true, 0, null, WindowStart));
    }

    [Fact]
    public void Resolve_LastIngestionOlderThanTheWindow_ButWithinTheHorizon_IsAMeasuredZero()
    {
        // Production 2026-11-26: Aetheus, Wordmorrow and AtlasTest delivered 10 minutes to 8 hours earlier and
        // were shown "waiting for data" between two visits.
        Assert.Equal(OnlineAudienceState.Measured,
            OnlineAudience.Resolve(true, 0, WindowStart.AddSeconds(-1), WindowStart));
        Assert.Equal(OnlineAudienceState.Measured,
            OnlineAudience.Resolve(true, 0, Now.AddHours(-OnlineAudience.CollectionHorizonHours), WindowStart));
    }

    [Fact]
    public void Resolve_LastIngestionOlderThanTheHorizon_IsWaiting()
    {
        Assert.Equal(OnlineAudienceState.Waiting,
            OnlineAudience.Resolve(true, 0, Now.AddHours(-OnlineAudience.CollectionHorizonHours).AddSeconds(-1), WindowStart));
    }

    [Fact]
    public void Resolve_IngestionInsideTheWindow_WithNoVisitor_IsAMeasuredZero()
    {
        Assert.Equal(OnlineAudienceState.Measured, OnlineAudience.Resolve(true, 0, WindowStart, WindowStart));
    }

    [Fact]
    public void Resolve_VisitorsPresent_AreMeasured_EvenWithoutAnIngestionTime()
    {
        Assert.Equal(OnlineAudienceState.Measured, OnlineAudience.Resolve(true, 2, null, WindowStart));
    }

    // O-14: the relay heartbeat says the site's analytics chain is alive even when nobody visited it.

    [Fact]
    public void Resolve_RecentRelayHeartbeat_WithoutAnyEvent_IsAMeasuredZero_NotNoDataReceived()
    {
        Assert.Equal(OnlineAudienceState.Measured,
            OnlineAudience.Resolve(true, 0, null, WindowStart, Now.AddMinutes(-1)));
        Assert.Equal(OnlineAudienceState.Measured,
            OnlineAudience.Resolve(true, 0, null, WindowStart, Now.AddMinutes(-OnlineAudience.RelayHeartbeatFreshMinutes)));
    }

    [Fact]
    public void Resolve_RecentRelayHeartbeat_WithEventsOlderThanTheHorizon_IsAMeasuredZero_NotWaiting()
    {
        var oldEvent = Now.AddHours(-OnlineAudience.CollectionHorizonHours).AddDays(-3);

        Assert.Equal(OnlineAudienceState.Measured,
            OnlineAudience.Resolve(true, 0, oldEvent, WindowStart, Now.AddMinutes(-4)));
    }

    [Fact]
    public void Resolve_StaleRelayHeartbeat_KeepsTheSilentChainSignals()
    {
        var stale = Now.AddMinutes(-OnlineAudience.RelayHeartbeatFreshMinutes).AddSeconds(-1);
        var oldEvent = Now.AddHours(-OnlineAudience.CollectionHorizonHours).AddSeconds(-1);

        Assert.Equal(OnlineAudienceState.NoDataReceived, OnlineAudience.Resolve(true, 0, null, WindowStart, stale));
        Assert.Equal(OnlineAudienceState.Waiting, OnlineAudience.Resolve(true, 0, oldEvent, WindowStart, stale));
    }

    [Fact]
    public void Resolve_NoRelayHeartbeat_KeepsTheEventOnlyRule_ForOlderRelays()
    {
        var oldEvent = Now.AddHours(-OnlineAudience.CollectionHorizonHours).AddSeconds(-1);

        Assert.Equal(OnlineAudienceState.NoDataReceived, OnlineAudience.Resolve(true, 0, null, WindowStart, null));
        Assert.Equal(OnlineAudienceState.Waiting, OnlineAudience.Resolve(true, 0, oldEvent, WindowStart, null));
        Assert.Equal(OnlineAudienceState.Measured, OnlineAudience.Resolve(true, 0, Now.AddHours(-1), WindowStart, null));
    }

    [Fact]
    public void Resolve_RecentRelayHeartbeat_WithAnalyticsOff_IsStillUnavailable()
    {
        Assert.Equal(OnlineAudienceState.Unavailable,
            OnlineAudience.Resolve(false, 0, null, WindowStart, Now.AddMinutes(-1)));
    }

    [Fact]
    public void Resolve_RecentRelayHeartbeat_WithVisitors_IsMeasured()
    {
        Assert.Equal(OnlineAudienceState.Measured,
            OnlineAudience.Resolve(true, 3, Now.AddMinutes(-1), WindowStart, Now.AddMinutes(-2)));
    }

    [Fact]
    public void Combine_MeasuredFirst_ThenWaiting_ThenNoData_ElseUnavailable()
    {
        Assert.Equal(OnlineAudienceState.Measured,
            OnlineAudience.Combine([OnlineAudienceState.Waiting, OnlineAudienceState.Measured, OnlineAudienceState.Unavailable]));
        Assert.Equal(OnlineAudienceState.Waiting,
            OnlineAudience.Combine([OnlineAudienceState.Unavailable, OnlineAudienceState.Waiting]));
        Assert.Equal(OnlineAudienceState.Waiting,
            OnlineAudience.Combine([OnlineAudienceState.Waiting, OnlineAudienceState.NoDataReceived]));
        Assert.Equal(OnlineAudienceState.Waiting,
            OnlineAudience.Combine([OnlineAudienceState.NoDataReceived, OnlineAudienceState.Waiting]));
        Assert.Equal(OnlineAudienceState.NoDataReceived,
            OnlineAudience.Combine([OnlineAudienceState.Unavailable, OnlineAudienceState.NoDataReceived]));
        Assert.Equal(OnlineAudienceState.Unavailable, OnlineAudience.Combine([]));
        Assert.Equal(OnlineAudienceState.Unavailable, OnlineAudience.Combine([OnlineAudienceState.Unavailable]));
    }
}
