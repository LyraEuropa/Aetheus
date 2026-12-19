// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Shared.Components.Agents;

public sealed record AgentReleaseManifestDto
{
    [Required, StringLength(50)]
    public string SoftwareVersion { get; init; } = string.Empty;
    [Range(1, int.MaxValue)]
    public int ProtocolVersion { get; init; }
    [Range(1, int.MaxValue)]
    public int MinimumSupportedProtocol { get; init; }
    [Range(1, int.MaxValue)]
    public int MaximumSupportedProtocol { get; init; }
    [MaxLength(128)]
    public List<string> SoftwareCapabilities { get; init; } = [];
    [MaxLength(16)]
    public List<AgentReleaseArchiveDto> Archives { get; init; } = [];
    public DateTime ProducedAtUtc { get; init; }
    [Required, StringLength(64)]
    public string Commit { get; init; } = string.Empty;

    /// <summary>The lowercase SHA-256 of the <c>scanner-manifest.json</c> the release's agent embeds (the value its
    /// heartbeat reports as <c>scanner-manifest:sha256:...</c>), written by the release build
    /// (<c>generate-agent-release-manifest.sh</c>). A backend embedding another scanner manifest cannot run scanner steps
    /// on that agent, so it never offers the release as an update (ADR-062, amendment of 2026-12-16). Null on a release
    /// built before that amendment: its scanner manifest is unknown.</summary>
    [RegularExpression("^[a-f0-9]{64}$")]
    public string? ScannerManifestSha256 { get; init; }

    /// <summary>The ADR-063 signature of <see cref="ScannerManifestSha256"/>, bound to the release's version and commit
    /// (<see cref="AgentReleaseSignatureFormat.ScannerManifestPayload"/>), written by <c>sign-agent-release</c>. It is a
    /// signature of its own, not a field of the archive payload, so agents built before it still verify their archives.
    /// Null when the release is unsigned (R-20) or was signed by a <c>sign-agent-release</c> that predates it: the
    /// digest is then not attested.</summary>
    public AgentReleaseSignatureDto? ScannerManifestSignature { get; init; }
}

public sealed record AgentReleaseArchiveDto
{
    [Required, StringLength(32)]
    public string Platform { get; init; } = string.Empty;
    [Required, StringLength(32)]
    public string Architecture { get; init; } = string.Empty;
    [Required, StringLength(255)]
    public string FileName { get; init; } = string.Empty;
    [Range(1, long.MaxValue)]
    public long SizeBytes { get; init; }
    [Required, RegularExpression("^[a-fA-F0-9]{64}$")]
    public string Sha256 { get; init; } = string.Empty;

    /// <summary>Null on a release the pipeline has not signed. Since R-20 (ADR-063 as amended) the backend adopts
    /// such a release and an agent installs such an archive after checking its size and SHA-256, both marking it "not
    /// signed"; a signature that is present but does not verify is still refused by both.</summary>
    public AgentReleaseSignatureDto? Signature { get; init; }
}

/// <summary>The detached ECDSA signature of one agent archive (ADR-063), written into the release manifest by the
/// <c>sign-agent-release</c> pipeline function and checked by the backend before it adopts the release and by the
/// agent before it installs the archive.</summary>
public sealed record AgentReleaseSignatureDto
{
    /// <summary>The scheme: <see cref="AgentReleaseSignatureFormat.Algorithm"/>.</summary>
    [Required, StringLength(32)]
    public string Algorithm { get; init; } = string.Empty;

    /// <summary>Which trusted public key verifies it: the first 32 hexadecimal digits of the SHA-256 of the key's
    /// SubjectPublicKeyInfo.</summary>
    [Required, RegularExpression("^[a-f0-9]{32}$")]
    public string KeyId { get; init; } = string.Empty;

    /// <summary>The base64 of the 64-byte IEEE P1363 (r then s) ECDSA signature of the signed payload.</summary>
    [Required, StringLength(128)]
    public string Value { get; init; } = string.Empty;
}
