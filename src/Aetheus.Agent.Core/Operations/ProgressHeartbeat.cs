// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;

namespace Aetheus.Agent.Core.Operations;

/// <summary>
/// Writes a progress line at a fixed interval while a long command runs, the job
/// the former <c>run-with-progress.sh</c> script did for the shell steps: a test suite can stay silent for
/// minutes, and a silent step cannot be told apart from a stalled runner. The lines stop as soon as the
/// work ends, whatever its outcome; they never change it.
/// </summary>
internal static class ProgressHeartbeat
{
    internal static async Task<T> RunAsync<T>(
        Func<Task<T>> work, TimeSpan interval, Func<TimeSpan, Task> report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        ArgumentNullException.ThrowIfNull(report);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);

        // Disposing the timer ends the beats without an exception: a pending WaitForNextTickAsync then
        // completes with false. It is disposed when the work ends, or earlier when the task is cancelled.
        using var timer = new PeriodicTimer(interval);
        using var cancelled = cancellationToken.Register(timer.Dispose);
        var beats = BeatAsync(timer, report, Stopwatch.GetTimestamp());
        try
        {
            return await work().ConfigureAwait(false);
        }
        finally
        {
            timer.Dispose();
            await beats.ConfigureAwait(false);
        }
    }

    private static async Task BeatAsync(PeriodicTimer timer, Func<TimeSpan, Task> report, long started)
    {
        while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
            await report(Stopwatch.GetElapsedTime(started)).ConfigureAwait(false);
    }
}
