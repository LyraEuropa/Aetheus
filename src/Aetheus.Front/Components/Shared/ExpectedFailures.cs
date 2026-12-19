// SPDX-License-Identifier: EUPL-1.2
using System.Net.WebSockets;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR;

namespace Aetheus.Front.Components.Shared;

/// <summary>
/// The failures the front meets in ordinary operation and handles without bothering the reader, with the
/// one Debug line each of them leaves (STD-NOSUPPRESS, O-39: no catch swallows an error silently). Anything
/// outside these sets is unexpected and propagates to the error boundary.
/// </summary>
public static class ExpectedFailures
{
    /// <summary>
    /// A realtime connection that cannot start, join or leave: the server is down or restarting, the
    /// negotiation was refused, the transport dropped, the connection is not (or no longer) active, or the
    /// page was left while it connected. A server that negotiates but whose transports all fail makes the
    /// SignalR client throw an <see cref="AggregateException"/> of <see cref="TransportFailedException"/>
    /// (E2E 2026-11-25); one that offers no transport the client supports, a
    /// <see cref="NoTransportSupportedException"/>. Both derive from <see cref="Exception"/> only, so they
    /// are named here. An aggregate is expected only when everything it holds is.
    /// </summary>
    public static bool IsRealtime(Exception exception) => exception switch
    {
        HttpRequestException or InvalidOperationException or OperationCanceledException or HubException
            or IOException or WebSocketException or TimeoutException
            or TransportFailedException or NoTransportSupportedException => true,
        AggregateException aggregate => aggregate.InnerExceptions.Count > 0 && aggregate.InnerExceptions.All(IsRealtime),
        _ => false,
    };

    /// <summary>A realtime step failed in an expected way: the view keeps working without live updates.</summary>
    public static void LogRealtimeUnavailable(this ILogger logger, Exception exception, string operation) =>
        logger.LogDebug(exception, "Realtime {Operation} unavailable; the view keeps working without live updates", operation);

    /// <summary>
    /// A read failed (an HTTP error response is already shown by <c>ErrorNotificationHandler</c>; an expired
    /// session is handled by the auth handler): the view keeps what it showed.
    /// </summary>
    public static void LogReadKept(this ILogger logger, Exception exception, string what) =>
        logger.LogDebug(exception, "{What} could not be read; the view keeps what it showed", what);

    /// <summary>Owned work was cancelled because its owner (page, dialog, newer request) ended it.</summary>
    public static void LogCancelled(this ILogger logger, string what) =>
        logger.LogDebug("{What} cancelled by its owner", what);

    /// <summary>A JS interop call had nothing to act on: the element unmounted or the runtime is gone.</summary>
    public static void LogJsSkipped(this ILogger logger, Exception exception, string identifier) =>
        logger.LogDebug(exception, "JS interop {Identifier} skipped: its element or runtime is gone", identifier);
}
