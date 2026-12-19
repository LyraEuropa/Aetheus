// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Agent.Core.Configuration;

/// <summary>
/// Applies the agent's own timeout bounds (<see cref="AetheusAgentOptions.MinTimeoutSeconds"/>,
/// <see cref="AetheusAgentOptions.MaxTimeoutSeconds"/>) to the timeout a task arrives with, once, before its executor
/// runs. Incident of 2026-12-03 (Astranya QA run 4529): the template's step declared five hours, the agent clamped
/// every timeout to one hour without a word and the step was killed at exactly sixty minutes. A timeout the agent
/// changes is now said in the task log, where the user reads the step, and as a warning in the agent log.
/// </summary>
public static class StepTimeoutResolver
{
    /// <summary>The timeout the task runs with: <paramref name="requestedSeconds"/> within the agent bounds. When it
    /// differs from the requested one, one task log line and one agent log warning say so.</summary>
    public static async Task<int> ResolveAsync(
        int taskId,
        int requestedSeconds,
        AetheusAgentOptions options,
        Func<string, TaskLogLevel, Task> onOutput,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(onOutput);
        ArgumentNullException.ThrowIfNull(logger);

        var applied = Math.Clamp(requestedSeconds, options.MinTimeoutSeconds, options.MaxTimeoutSeconds);
        if (applied == requestedSeconds)
            return applied;

        var bound = applied < requestedSeconds
            ? string.Create(CultureInfo.InvariantCulture, $"the agent maximum (Aetheus:MaxTimeoutSeconds = {options.MaxTimeoutSeconds} s)")
            : string.Create(CultureInfo.InvariantCulture, $"the agent minimum (Aetheus:MinTimeoutSeconds = {options.MinTimeoutSeconds} s)");
        await onOutput(
            string.Create(CultureInfo.InvariantCulture,
                $"[aetheus] Step timeout changed from {requestedSeconds} s to {applied} s by {bound}."),
            TaskLogLevel.Warning).ConfigureAwait(false);
        logger.LogWarning(
            "Task {TaskId}: step timeout changed from {Requested}s to {Applied}s by the agent bounds ({Min}s..{Max}s)",
            taskId, requestedSeconds, applied, options.MinTimeoutSeconds, options.MaxTimeoutSeconds);
        return applied;
    }
}
