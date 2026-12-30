// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Tasks;

/// <summary>
/// How long the server believes that a task it cancelled may still run, when its agent does not report the stop (its
/// process tree gone). The agent notices the cancellation on its next reconcile pass (a few seconds while it works) and
/// then terminates the tree, waiting at most 10 s for it; 2 minutes covers that with a wide margin. An agent that is
/// offline, restarted, or too old to report never answers. A cancelled run waits that long before its cleanup (R-12), and
/// the task keeps its run's place on the server as long (D21-27).
/// </summary>
internal static class CancelledTaskStop
{
    internal static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(2);
}
