// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel;
using System.Diagnostics;

namespace Aetheus.Back.Components.Git;

/// <summary>
/// Kills a git child process and its descendants, as far as the backend is allowed to.
/// <para>
/// <see cref="Process.Kill(bool)"/> throws <see cref="InvalidOperationException"/> for a process that has
/// already exited (the expected race at the end of a stream or a timeout), and reports a tree it could not
/// kill whole with an <see cref="AggregateException"/>, a <see cref="Win32Exception"/> or an
/// <see cref="UnauthorizedAccessException"/> (<see cref="NotSupportedException"/> on a platform without
/// tree termination). Left uncaught in a <c>catch</c> or a <c>Dispose</c>, such a refusal replaced the
/// request's real failure or escaped a fire-and-forget teardown. Here the race is logged at Debug, the
/// refusal at Warning followed by a kill of the root process alone, and a root that could not be killed
/// at Error: it may keep running after its request ended.
/// </para>
/// </summary>
internal static class GitProcessTermination
{
    /// <summary>Kills <paramref name="process"/> and its tree. Returns false when it had already exited.</summary>
    internal static bool Kill(Process process, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(process);
        return Kill(process.Kill, process.Id, logger);
    }

    /// <param name="kill">The kill primitive: <c>true</c> for the whole tree, <c>false</c> for the process
    /// alone (<see cref="Process.Kill(bool)"/>). A parameter so the refusal paths can be proved without a
    /// process the backend may not signal.</param>
    /// <param name="processId">Only used to name the process in the log.</param>
    /// <param name="logger">Receives the race and the refusals.</param>
    /// <returns>False when the process had already exited, true otherwise (killed or not).</returns>
    internal static bool Kill(Action<bool> kill, int processId, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(kill);
        ArgumentNullException.ThrowIfNull(logger);
        try
        {
            kill(true);
            return true;
        }
        catch (InvalidOperationException ex)
        {
            logger.LogDebug(ex, "git process {ProcessId} had already exited; nothing to kill", processId);
            return false;
        }
        catch (Exception ex) when (IsRefusal(ex))
        {
            logger.LogWarning(ex,
                "Could not kill the whole process tree of git process {ProcessId}; killing the process itself",
                processId);
        }

        try
        {
            kill(false);
        }
        catch (InvalidOperationException ex)
        {
            logger.LogDebug(ex, "git process {ProcessId} exited before it could be killed on its own", processId);
            return false;
        }
        catch (Exception ex) when (IsRefusal(ex))
        {
            logger.LogError(ex, "git process {ProcessId} could not be killed; it may keep running after its request ended", processId);
        }
        return true;
    }

    private static bool IsRefusal(Exception ex) =>
        // Process.Kill(true) throws AggregateException only for a tree it could not fully terminate.
        ex is Win32Exception or UnauthorizedAccessException or AggregateException or NotSupportedException;
}
