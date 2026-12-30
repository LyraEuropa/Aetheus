// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Pipelines;

/// <summary>
/// type: trigger - <c>skip_without_agent:</c>, an optional child pipeline that needs an agent of one system (user decision
/// 2026-12-21: the Windows CI of a desktop application, skipped when no Windows agent is there instead of waiting hours and
/// failing). The step ends <c>Skipped</c>, with its reason on the step and on the run, once no agent of <see cref="Os"/> able
/// to run pipelines has been online for <see cref="WaitSeconds"/>: no child run is started while none is online, and one that
/// was started and that no agent has picked is cancelled.
/// <para>An agent that is online but busy (another run, its own update, the updates of its system) is waited for exactly as
/// without this block, the step's <c>timeout_seconds</c> included, and so is a child an agent has picked. The skipped step
/// publishes <see cref="Outputs"/> as its outputs, so the stages after it can tell (a variable for a condition, a grade cap,
/// a reason).</para>
/// </summary>
public sealed record PipelineTriggerAgentWaitDefinition
{
    /// <summary>The wait applied when <see cref="WaitSeconds"/> is empty or does not resolve to a positive whole number: two
    /// minutes, enough for an agent that restarts or updates itself to come back.</summary>
    public const int DefaultWaitSeconds = 120;

    /// <summary>The longest wait a literal <see cref="WaitSeconds"/> may write (one day).</summary>
    public const int MaxWaitSeconds = 86_400;

    /// <summary><c>linux</c> or <c>windows</c>: the system of the agent the child needs.</summary>
    public string? Os { get; init; }

    /// <summary>How long no agent of the system may be online before the step is skipped, in seconds: a whole number, or a
    /// <c>$(VARIABLE)</c> resolved from the run's variables. Empty: <see cref="DefaultWaitSeconds"/>. The absence is read by
    /// the reconciliation sweep, once a minute: the skip comes at the first reading past the wait. The time an agent is online
    /// and busy does not count.</summary>
    public string? WaitSeconds { get; init; }

    /// <summary>The outputs the skipped step publishes (name to value, values substituted from the run's variables).</summary>
    public Dictionary<string, string> Outputs { get; init; } = [];
}
