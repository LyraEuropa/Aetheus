// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Agents;

public enum AgentCompatibilityReason
{
    NoHeartbeat = 0,
    Current = 1,
    OlderSoftware = 2,
    OptionalCapabilityMissing = 3,
    UnsupportedProtocol = 4,
    InvalidSoftwareVersion = 5,
    RequiredCapabilityMissing = 6,
    NoAgentReleasePublished = 7,

    /// <summary>The scanner manifest SHA-256 the release declares, signed or not, differs from the backend's: updates are
    /// refused (refusing needs no trust).</summary>
    ScannerManifestDiffers = 8,

    /// <summary>The transition exception: the release declares no scanner manifest SHA-256 (built before the amendment of
    /// 2026-12-16), or declares the backend's without signing it (signed by a pre-amendment signer), and the server is a
    /// pipeline runner: not offered by "update all", only by an explicit update, which carries a warning.</summary>
    ScannerManifestUnknown = 9
}
