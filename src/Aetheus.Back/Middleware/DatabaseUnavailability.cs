// SPDX-License-Identifier: EUPL-1.2
using System.Net.Sockets;
using Npgsql;

namespace Aetheus.Back.Middleware;

/// <summary>Tells "the database is stopped or cannot be reached" (503, the caller may retry) from every other fault (500).
/// EF Core wraps the driver's exception (<see cref="InvalidOperationException"/>, <see cref="DbUpdateException"/>), so the
/// whole chain is read.</summary>
internal static class DatabaseUnavailability
{
    /// <summary>How long a caller is asked to wait: about the restart of the database container.</summary>
    internal const string RetryAfterSeconds = "10";

    internal static bool Is(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException server) return IsServerGoingAway(server.SqlState);
            if (current is NpgsqlException driver) return IsConnectionLost(driver);
        }

        return false;
    }

    // 57P01 stopped by an administrator, 57P02 crashed, 57P03 starting up or shutting down, class 08 connection failure,
    // except 08P01: the server answers and refuses what this driver sent, which a retry does not cure.
    private static bool IsServerGoingAway(string sqlState) =>
        sqlState is PostgresErrorCodes.AdminShutdown or PostgresErrorCodes.CrashShutdown or PostgresErrorCodes.CannotConnectNow
        || (sqlState.StartsWith("08", StringComparison.Ordinal) && sqlState != PostgresErrorCodes.ProtocolViolation);

    // A connection that cannot be opened or that breaks has a socket or a stream failure below it, or a TimeoutException
    // when nothing answered in time (the pool included). A statement that outlives its command timeout is a
    // TimeoutException too, but the database answers there: it stays a 500. Only Npgsql's message tells the two apart
    // ("Exception while reading from stream", "... writing to stream").
    private static bool IsConnectionLost(NpgsqlException driver)
    {
        for (var inner = driver.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (inner is SocketException or IOException) return true;
            if (inner is TimeoutException) return !driver.Message.StartsWith("Exception while", StringComparison.Ordinal);
        }

        return false;
    }
}
