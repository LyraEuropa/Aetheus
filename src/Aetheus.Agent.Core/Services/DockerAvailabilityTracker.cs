// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Agent.Core.Services;

/// <summary>
/// Turns successive <see cref="DockerProbeOutcome"/>s into the Docker availability the heartbeat
/// reports (R-31). The backend refuses container-isolated stages while it reads <c>false</c>, so a
/// daemon that is merely slow to answer during heavy builds must not flip the capability: an
/// <see cref="DockerProbeOutcome.Indeterminate"/> probe keeps the last confirmed state, but only
/// within <see cref="AgentRuntimeDefaults.DockerProbeIndeterminateHold"/> of that confirmation, so a
/// daemon that stays hung is reported unavailable. A definitive
/// <see cref="DockerProbeOutcome.Unavailable"/> or <see cref="DockerProbeOutcome.UnsupportedEngine"/> answer is
/// reported at once (fail-closed), and with
/// no confirmed state yet the tracker reports <c>false</c>.
/// </summary>
public sealed class DockerAvailabilityTracker(TimeProvider time)
{
    private readonly object _sync = new();
    private readonly DateTimeOffset _startedAt = time.GetUtcNow();
    private bool _confirmedAvailable;
    private bool _everAvailable;
    private DateTimeOffset? _confirmedAt;

    /// <summary>
    /// R-61: true while no probe of this agent process has found Docker yet and the process started less than
    /// <see cref="AgentRuntimeDefaults.DockerStartupReprobeWindow"/> ago. Right after a host boot the agent can start
    /// before the Docker daemon answers; the heartbeat then probes again on every beat instead of keeping that first
    /// "unavailable" for a whole slow-inventory period, so the backend learns that Docker is up within one beat.
    /// </summary>
    public bool AwaitingFirstAnswer
    {
        get
        {
            lock (_sync)
            {
                return !_everAvailable && time.GetUtcNow() - _startedAt <= AgentRuntimeDefaults.DockerStartupReprobeWindow;
            }
        }
    }

    public bool Observe(DockerProbeOutcome outcome)
    {
        lock (_sync)
        {
            var now = time.GetUtcNow();
            switch (outcome)
            {
                case DockerProbeOutcome.Available:
                    _confirmedAvailable = true;
                    _everAvailable = true;
                    _confirmedAt = now;
                    return true;
                case DockerProbeOutcome.Unavailable:
                // An engine that cannot run the Linux images is a definitive answer too, not a slow daemon.
                case DockerProbeOutcome.UnsupportedEngine:
                    _confirmedAvailable = false;
                    _confirmedAt = now;
                    return false;
                default:
                    return _confirmedAvailable
                        && _confirmedAt is { } confirmedAt
                        && now - confirmedAt <= AgentRuntimeDefaults.DockerProbeIndeterminateHold;
            }
        }
    }
}
