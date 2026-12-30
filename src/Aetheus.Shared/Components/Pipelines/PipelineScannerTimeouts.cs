// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Pipelines;

/// <summary>
/// The two limits of a <c>type: scanner</c> step. The step's <c>timeout_seconds</c> bounds the scan (preparation and
/// publication included); the wait for a scanner slot on the server has its own bound,
/// <see cref="SlotWaitSeconds"/>. The agent task carries the sum as its timeout, so the backend watchdog never ends a
/// task the agent still counts as within its limits, and the scan's own part in <see cref="ScanTimeoutVariable"/>.
/// Until 2026-12-26 the wait consumed the step's timeout: run 6068 waited 722 s of its 900 s behind another scan of
/// its own stage and was ended after 172 s of scanning.
/// </summary>
public static class PipelineScannerTimeouts
{
    /// <summary>Longest wait for a scanner slot. Above what the two other heavy scans of the shipped security stage may
    /// take at their own limit (2 × 1 200 s), and low enough for wait plus scan to fit in the 7 200 s a candidate
    /// gives its security pipeline.</summary>
    public const int SlotWaitSeconds = 3600;

    /// <summary>Environment variable of the agent task: the seconds the scan itself may take.</summary>
    public const string ScanTimeoutVariable = "AETHEUS_SCANNER_TIMEOUT_SECONDS";

    /// <summary>The timeout of the agent task: the wait for a slot, then the scan.</summary>
    public static int TaskTimeoutSeconds(int scanTimeoutSeconds) => scanTimeoutSeconds + SlotWaitSeconds;
}
