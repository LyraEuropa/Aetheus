// SPDX-License-Identifier: EUPL-1.2
using System.Runtime.CompilerServices;

namespace Aetheus.Front.Components.Shared;

/// <summary>
/// Helpers around <see cref="HubConnection"/> realtime wiring.
/// </summary>
public static class HubConnectionExtensions
{
    // The catch-up span of each connection the factory built, so RejoinOnReconnect can report when its
    // refetch is done without changing the signature every realtime site already calls. Weak keys: a
    // page-scoped connection is collected with its page.
    private static readonly ConditionalWeakTable<HubConnection, ReconnectCatchUp> CatchUps = new();

    // The realtime logger of the factory that built each connection, for the failures handled here.
    private static readonly ConditionalWeakTable<HubConnection, ILogger> Loggers = new();

    /// <summary>
    /// Reports every reconnect of <paramref name="connection"/> to <paramref name="status"/>, from the
    /// moment it starts reconnecting until the re-join handlers registered afterwards have finished.
    /// Called by <see cref="HubConnectionFactory.Create"/> before any caller can register a handler, so
    /// its own Reconnected handler always runs first.
    /// </summary>
    internal static void ReportCatchUpTo(this HubConnection connection, RealtimeSyncStatus status, ILogger logger)
    {
        Loggers.AddOrUpdate(connection, logger);
        var catchUp = new ReconnectCatchUp(status);
        CatchUps.AddOrUpdate(connection, catchUp);
        connection.Reconnecting += _ => { catchUp.Begin(); return Task.CompletedTask; };
        connection.Reconnected += _ => { catchUp.TransportRestored(); return Task.CompletedTask; };
        connection.Closed += _ => { catchUp.End(); return Task.CompletedTask; };
    }

    /// <summary>
    /// Registers a <see cref="HubConnection.Reconnected"/> handler that runs <paramref name="rejoin"/>.
    /// SignalR group membership is per-connection and is lost when the transport silently reconnects,
    /// so every page that joined a group must re-join (and usually refresh) once the socket is back.
    /// Centralizing the registration keeps that contract consistent across the ~20 realtime sites and
    /// gives a single stable signature to wire from page code-behind.
    /// </summary>
    /// <param name="connection">The hub connection to wire.</param>
    /// <param name="rejoin">
    /// Work to run after each reconnect - typically re-join the relevant group(s) and refresh state.
    /// An expected realtime or read failure is logged (Debug) so a transient post-reconnect failure cannot
    /// fault the connection; anything else reaches SignalR's handler error log.
    /// </param>
    public static void RejoinOnReconnect(this HubConnection connection, Func<Task> rejoin)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(rejoin);

        // The refetch is part of the catch-up the "synchronising" indicator waits for.
        CatchUps.TryGetValue(connection, out var catchUp);
        catchUp?.AddRejoinHandler();
        connection.Reconnected += async _ =>
        {
            try { await rejoin(); }
            catch (Exception exception) when (ExpectedFailures.IsRealtime(exception) || exception is System.Text.Json.JsonException)
            {
                LoggerOf(connection).LogRealtimeUnavailable(exception, "rejoin after reconnect");
            }
            finally { catchUp?.RejoinFinished(); }
        };
    }

    /// <summary>
    /// Re-opens <paramref name="connection"/> so a fresh negotiate lands on the backend the proxy
    /// routes to now (see <see cref="HubConnectionFactory.BackendReplaced"/>), then runs
    /// <paramref name="rejoin"/> once. The same connection object is stopped and started again, so no
    /// second connection can pile up. A connection already connecting or reconnecting is left alone:
    /// its attempt negotiates afresh anyway and its own Reconnected handler re-joins. Callers serialize
    /// calls themselves. Returns false when nothing was restarted.
    /// </summary>
    public static async Task<bool> RestartOnCurrentBackendAsync(this HubConnection connection, Func<Task> rejoin)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(rejoin);

        if (connection.State is HubConnectionState.Connecting or HubConnectionState.Reconnecting)
            return false;
        if (connection.State == HubConnectionState.Connected)
            await connection.StopAsync();
        await connection.StartAsync();
        await rejoin();
        return true;
    }

    /// <summary>
    /// Leaves a hub group before the connection is disposed. Best effort: a connection that is not (or no
    /// longer) active, or a transport that dropped, loses every group membership anyway, so such a failure
    /// is logged (Debug) and the caller goes on disposing; any other failure propagates. A connection still
    /// opening has joined nothing, and a call made on it waits for the end of that start (two minutes when the
    /// server does not answer): it is skipped, so the disposal that follows cancels the start at once.
    /// </summary>
    public static async Task LeaveBestEffortAsync(this HubConnection connection, string method, params object?[] args)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.State is HubConnectionState.Connecting or HubConnectionState.Reconnecting) return;
        try
        {
            await connection.InvokeCoreAsync(method, args);
        }
        catch (Exception exception) when (ExpectedFailures.IsRealtime(exception))
        {
            LoggerOf(connection).LogRealtimeUnavailable(exception, method);
        }
    }

    /// <summary>
    /// Leaves every server group (best effort, see <see cref="LeaveBestEffortAsync"/>), then disposes
    /// <paramref name="connection"/>.
    /// </summary>
    public static async Task LeaveAllServersAndDisposeAsync(this HubConnection connection)
    {
        await connection.LeaveBestEffortAsync("LeaveAllServers").ConfigureAwait(false);
        await connection.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Leaves the entity-update group of <paramref name="resourceType"/> (best effort, see
    /// <see cref="LeaveBestEffortAsync"/>), then disposes <paramref name="connection"/>.
    /// </summary>
    public static async Task LeaveEntityUpdatesAndDisposeAsync(
        this HubConnection connection,
        ResourceType resourceType)
    {
        await connection.LeaveBestEffortAsync("LeaveEntityUpdates", resourceType).ConfigureAwait(false);
        await connection.DisposeAsync().ConfigureAwait(false);
    }

    private static ILogger LoggerOf(HubConnection connection) =>
        Loggers.TryGetValue(connection, out var logger)
            ? logger
            : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
}
