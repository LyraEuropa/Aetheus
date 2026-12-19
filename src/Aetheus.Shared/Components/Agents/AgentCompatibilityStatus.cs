// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Agents;

public enum AgentCompatibilityStatus
{
    Unknown = 0,
    UpToDate = 1,
    UpdateRecommended = 2,
    UpdateRequired = 3,

    /// <summary>No agent release is published on this instance yet (ADR-062): the installed agent cannot
    /// be compared with a release, and no update can be offered until the aetheus-agent pipeline publishes one.</summary>
    UpdatesUnavailable = 4,

    /// <summary>The release offered (or the one the agent runs) was built with another scanner manifest than the one
    /// this backend embeds, or with one nobody attested, for a pipeline runner (ADR-062, amendment of 2026-12-16): an
    /// agent on it could run no scanner step for this backend, so it is never "up to date" nor "update recommended".
    /// The reason says which: <see cref="AgentCompatibilityReason.ScannerManifestDiffers"/> or
    /// <see cref="AgentCompatibilityReason.ScannerManifestUnknown"/>.</summary>
    ScannerManifestIncompatible = 5
}
