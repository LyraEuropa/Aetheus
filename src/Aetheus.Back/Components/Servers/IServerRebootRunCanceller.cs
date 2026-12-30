// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Servers;

/// <summary>Cancels the pipeline run of a step the scheduled reboot cuts. Declared here and implemented by the Pipelines
/// module, which sits above this one.</summary>
internal interface IServerRebootRunCanceller
{
    /// <summary>Cancels the run and every run it triggered, as Aetheus and with this reason: the run ends cancelled, never
    /// successful. False when it could not be cancelled.</summary>
    Task<bool> CancelAsync(int runId, string reason, CancellationToken ct);
}
