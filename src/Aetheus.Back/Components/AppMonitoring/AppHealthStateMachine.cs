// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.AppMonitoring;

/// <summary>
/// Pure anti-flapping availability state machine (ADR-021 phase 1). Extracted as a static so the
/// threshold / flapping / Unknown-initial behaviour is unit-testable without EF or a service.
/// </summary>
public static class AppHealthStateMachine
{
    public readonly record struct Transition(
        AppHealthStatus Status,
        int ConsecutiveFailures,
        int ConsecutiveSuccesses,
        bool Changed);

    /// <summary>
    /// Applies one probe result to the current state. <see cref="AppHealthStatus.Down"/> is declared only
    /// after <paramref name="failureThreshold"/> consecutive failures; <see cref="AppHealthStatus.Up"/> only
    /// after <paramref name="recoveryThreshold"/> consecutive successes. The app stays
    /// <see cref="AppHealthStatus.Unknown"/> until a threshold is first crossed - never green by default.
    /// R-32: a successful result that answers an immediate (manual) probe (<paramref name="immediate"/>) is a deliberate,
    /// confirmed reading, so it sets <see cref="AppHealthStatus.Up"/> without waiting for the recovery threshold; a failed
    /// manual probe follows the regular rules, so a single failure never declares the application down.
    /// </summary>
    public static Transition Apply(
        AppHealthStatus current,
        int consecutiveFailures,
        int consecutiveSuccesses,
        bool isUp,
        int failureThreshold,
        int recoveryThreshold,
        bool immediate = false)
    {
        var fails = failureThreshold < 1 ? 1 : failureThreshold;
        var recovers = recoveryThreshold < 1 ? 1 : recoveryThreshold;

        if (isUp)
        {
            consecutiveSuccesses++;
            consecutiveFailures = 0;
        }
        else
        {
            consecutiveFailures++;
            consecutiveSuccesses = 0;
        }

        var next = current;
        if (isUp && (immediate || consecutiveSuccesses >= recovers))
            next = AppHealthStatus.Up;
        else if (!isUp && consecutiveFailures >= fails)
            next = AppHealthStatus.Down;
        else if (current != AppHealthStatus.Unknown)
            next = AppHealthStatus.Degraded;

        return new Transition(next, consecutiveFailures, consecutiveSuccesses, next != current);
    }
}
