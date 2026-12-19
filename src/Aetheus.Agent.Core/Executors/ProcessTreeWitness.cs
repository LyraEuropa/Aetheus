// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;

namespace Aetheus.Agent.Core.Executors;

/// <summary>
/// Every descendant ever seen under a step's root process, by process id and start time.
/// <para>
/// Nightly runs 4074 to 4523 (2026-12-04): the compile outlived its 30 min timeout by an hour. A walk of the tree by
/// parent id (<see cref="ProcessTreeSnapshot"/>, <see cref="Process.Kill(bool)"/>) only reaches the processes still
/// below the root at the instant of the stop; a descendant whose parent already ended (the build's own process
/// killed by the out-of-memory killer, a background job of a shell that returned) has been handed to init or a
/// subreaper and escapes it, holding the step's output pipes and its memory. The resource monitor samples the tree
/// every second; what it saw is recorded here so the stop can also kill the descendants that left the tree.
/// </para>
/// </summary>
internal sealed class ProcessTreeWitness
{
    private readonly ConcurrentDictionary<int, long> _seen = new();

    /// <summary>Records the descendants of one sample (the root itself is not a descendant).</summary>
    internal void Record(int rootProcessId, IEnumerable<ProcessResourceSample> samples)
    {
        foreach (var sample in samples)
        {
            if (sample.ProcessId != rootProcessId)
                _seen[sample.ProcessId] = sample.StartedAtTicks;
        }
    }

    /// <summary>The witnessed descendants that still run as the same process (same id and start time) and are not
    /// in <paramref name="alreadyKnown"/>: the ones a walk from the root no longer reaches.</summary>
    internal IReadOnlyList<Process> CaptureEscaped(IEnumerable<int> alreadyKnown)
    {
        var known = alreadyKnown.ToHashSet();
        var escaped = new List<Process>();
        foreach (var (processId, startedAtTicks) in _seen)
        {
            if (known.Contains(processId))
                continue;
            var candidate = TryOpenSameProcess(processId, startedAtTicks);
            if (candidate is not null)
                escaped.Add(candidate);
        }

        return escaped;
    }

    // A reused process id is another process: only the exact start time recorded proves it is the descendant seen.
    private static Process? TryOpenSameProcess(int processId, long startedAtTicks)
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById(processId);
            if (!process.HasExited && process.StartTime.ToUniversalTime().Ticks == startedAtTicks)
            {
                var same = process;
                process = null;
                return same;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception
            or NotSupportedException)
        {
            // Exited since it was seen, or no longer readable: nothing of it to stop.
            return null;
        }
        finally
        {
            process?.Dispose();
        }

        return null;
    }
}
