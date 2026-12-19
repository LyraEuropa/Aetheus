// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Agents;

public enum AgentUpdateQueueOutcome
{
    Queued = 0,
    WaitingForIdle = 1,
    ExistingRequest = 2,
    AlreadyUpToDate = 3,
    Offline = 4,

    /// <summary>Skipped by "update all": the release would not match this backend's scanner manifest, or its scanner
    /// manifest is unknown and the server is a pipeline runner (<see cref="AgentCompatibilityStatus.ScannerManifestIncompatible"/>).</summary>
    ScannerManifestIncompatible = 5
}
