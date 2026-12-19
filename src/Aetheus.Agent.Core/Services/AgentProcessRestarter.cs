// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Agent.Core.Services;

/// <param name="exitJournal">Where the reason is written before the process ends.</param>
/// <param name="exit">Ends the process; the real <see cref="Environment.Exit(int)"/> unless a test replaces it.</param>
/// <param name="lifetime">The host's lifetime, whose stopping signal is the update helper's clean service stop.</param>
/// <param name="timeProvider">The clock of the wait for that stop.</param>
/// <param name="isWindows">The platform; the real one unless a test supplies its own.</param>
internal sealed class AgentProcessRestarter(
    IAgentExitJournal exitJournal,
    Action<int>? exit = null,
    IHostApplicationLifetime? lifetime = null,
    TimeProvider? timeProvider = null,
    bool? isWindows = null) : IAgentProcessRestarter
{
    /// <summary>
    /// How long a Windows agent waits, after handing a self-update to the helper, for the helper to stop the
    /// service. The helper asks for the stop (sc.exe stop) as soon as it starts; it only fails to when its account
    /// lacks SERVICE_STOP on the service, a host whose installer predates that grant.
    /// </summary>
    internal static readonly TimeSpan SelfUpdateStopGrace = TimeSpan.FromSeconds(120);

    private readonly Action<int> _exit = exit ?? Environment.Exit;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly bool _isWindows = isWindows ?? OperatingSystem.IsWindows();

    public void Restart(string reason)
    {
        // Written before the exit, so the next process can tell the backend why this one ended.
        exitJournal.RecordExit(AgentExitKinds.Restart, reason);
        Console.Error.WriteLine(reason);
        _exit(1);
    }

    public async Task RestartAfterSelfUpdateAsync(string reason)
    {
        if (_isWindows && lifetime is not null)
        {
            var stopping = lifetime.ApplicationStopping;
            var stopRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = stopping.Register(() => stopRequested.TrySetResult());
            using var graceEnd = new CancellationTokenSource();
            var first = await Task.WhenAny(
                stopRequested.Task,
                Task.Delay(SelfUpdateStopGrace, _time, graceEnd.Token)).ConfigureAwait(false);
            if (first == stopRequested.Task)
            {
                // The helper stopped the service: the host ends cleanly (exit code 0), the service manager
                // schedules no recovery restart, and the helper starts the service once the files are in place.
                await graceEnd.CancelAsync().ConfigureAwait(false);
                return;
            }
            reason += $" The update helper did not stop the service within {SelfUpdateStopGrace.TotalSeconds:0} seconds; "
                + "the service manager's recovery restart is used instead.";
        }
        Restart(reason);
    }
}
