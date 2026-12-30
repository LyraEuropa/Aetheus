// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Shared.Components.Pipelines;

namespace Aetheus.Agent.Core.Operations;

/// <summary>
/// Splits a scanner task's timeout between the wait for a slot and the scan (<see cref="PipelineScannerTimeouts"/>).
/// A backend older than that split sends no scan timeout and ends the task at its timeout whatever the agent does: the
/// wait and the scan then share that single limit, as before.
/// </summary>
internal sealed record ScannerTimeLimits(int TaskSeconds, int ScanSeconds, int SlotWaitSeconds)
{
    internal static ScannerTimeLimits From(IReadOnlyDictionary<string, string> environment, int taskTimeoutSeconds)
    {
        var task = Math.Max(1, taskTimeoutSeconds);
        return ScannerOperationSupport.TryPositiveInt(environment, PipelineScannerTimeouts.ScanTimeoutVariable, out var scan)
            && scan < task
                ? new ScannerTimeLimits(task, scan, task - scan)
                : new ScannerTimeLimits(task, task, task);
    }

    /// <summary>The seconds the scan has once its slot is obtained: all of its own limit when the two are split.</summary>
    internal int ScanSecondsAfter(TimeSpan waited) =>
        Math.Clamp(TaskSeconds - (int)waited.TotalSeconds, 1, ScanSeconds);
}
