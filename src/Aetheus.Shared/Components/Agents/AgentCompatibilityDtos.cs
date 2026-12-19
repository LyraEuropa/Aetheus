// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Shared.Components.Agents;

public sealed record AgentCompatibilityDto
{
    public AgentCompatibilityStatus Status { get; init; }
    public AgentCompatibilityReason Reason { get; init; }
    public string InstalledVersion { get; init; } = string.Empty;
    public string TargetVersion { get; init; } = string.Empty;
    public int? AgentProtocolVersion { get; init; }
    public int MinimumSupportedProtocol { get; init; }
    public int MaximumSupportedProtocol { get; init; }
    public List<string> PresentCapabilities { get; init; } = [];
    public List<string> MissingCapabilities { get; init; } = [];

    /// <summary>R-20 (ADR-063 as amended): the release offered (<see cref="TargetVersion"/>) has an archive with no
    /// signature. It can be deployed; the UI marks it "Non signé".</summary>
    public bool TargetReleaseUnsigned { get; init; }

    /// <summary>R-20: the installed agent came from a release with no signature (an update reported it installed an
    /// unsigned archive, or the agent runs the version of the unsigned release offered). The UI marks it "Non signé".</summary>
    public bool InstalledReleaseUnsigned { get; init; }

    /// <summary>The scanner manifest SHA-256 the release offered declares, signed or not, null when it declares none
    /// (ADR-062, amendment of 2026-12-16). With reason <c>ScannerManifestUnknown</c> it is not attested.</summary>
    public string? TargetScannerManifestSha256 { get; init; }

    /// <summary>The scanner manifest SHA-256 this backend embeds, which a runner must report to run scanner steps.</summary>
    public string BackendScannerManifestSha256 { get; init; } = string.Empty;
}

public sealed record AgentCompatibilitySummaryDto
{
    public int UpToDate { get; init; }
    public int UpdateRecommended { get; init; }
    public int UpdateRequired { get; init; }
    public int Unknown { get; init; }
    public int UpdatesUnavailable { get; init; }
    public int ScannerManifestIncompatible { get; init; }
}
