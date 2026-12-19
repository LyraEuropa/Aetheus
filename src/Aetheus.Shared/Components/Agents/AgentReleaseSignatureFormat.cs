// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;
using System.Text;

namespace Aetheus.Shared.Components.Agents;

/// <summary>
/// The signature scheme of an agent archive (ADR-063): ECDSA over NIST P-256 with SHA-256, the signature in IEEE P1363
/// form (r then s, 64 bytes). What is signed is not the file alone but a small text payload that also names the release
/// the file belongs to, so a validly signed archive cannot be passed off under another version, commit, platform or file
/// name (a compromised server replaying an old signed archive as the new release):
/// <code>
/// aetheus-agent-release-signature-v1
/// softwareVersion=...
/// commit=...
/// platform=...
/// architecture=...
/// fileName=...
/// sizeBytes=...
/// sha256=...
/// </code>
/// Every line ends with a line feed, the commit and the SHA-256 are lowercase hexadecimal. The one place that builds the
/// payload is <see cref="Payload"/>: the signer, the backend and the agent all call it, so they cannot drift apart.
/// </summary>
public static class AgentReleaseSignatureFormat
{
    /// <summary>The only scheme: ECDSA P-256, SHA-256, IEEE P1363 signature.</summary>
    public const string Algorithm = "ecdsa-p256-sha256";

    /// <summary>The length of an IEEE P1363 P-256 signature, two 32-byte integers.</summary>
    public const int SignatureLength = 64;

    private const string PayloadTag = "aetheus-agent-release-signature-v1";
    private const string ScannerManifestPayloadTag = "aetheus-agent-release-scanner-manifest-v1";
    private const string CurveOid = "1.2.840.10045.3.1.7";

    /// <summary>The exact bytes that are signed. A field holding a line break is refused: it could forge another
    /// field of the payload.</summary>
    public static byte[] Payload(
        string softwareVersion, string commit, string platform, string architecture, string fileName, long sizeBytes, string sha256)
    {
        string[] fields = [softwareVersion, commit, platform, architecture, fileName, sha256];
        if (fields.Any(field => string.IsNullOrEmpty(field) || field.Contains('\n') || field.Contains('\r')))
            throw new ArgumentException("A signed release field is empty or holds a line break.");
        return Encoding.UTF8.GetBytes(
            $"{PayloadTag}\nsoftwareVersion={softwareVersion}\ncommit={commit.ToLowerInvariant()}\nplatform={platform}\n"
            + $"architecture={architecture}\nfileName={fileName}\nsizeBytes={sizeBytes}\nsha256={sha256.ToLowerInvariant()}\n");
    }

    /// <summary>The exact bytes signed to attest the scanner manifest a release was built with (ADR-062, amendment of
    /// 2026-12-16): a payload of its own, bound to the release's version and commit so a valid attestation cannot be
    /// moved to another release.
    /// <code>
    /// aetheus-agent-release-scanner-manifest-v1
    /// softwareVersion=...
    /// commit=...
    /// scannerManifestSha256=...
    /// </code>
    /// It is not added to the archive payload (<see cref="Payload"/>): agents built before it verify archives with the
    /// archive payload only, and would refuse every release whose archive payload changed.</summary>
    public static byte[] ScannerManifestPayload(string softwareVersion, string commit, string scannerManifestSha256)
    {
        string[] fields = [softwareVersion, commit, scannerManifestSha256];
        if (fields.Any(field => string.IsNullOrEmpty(field) || field.Contains('\n') || field.Contains('\r')))
            throw new ArgumentException("A signed release field is empty or holds a line break.");
        return Encoding.UTF8.GetBytes(
            $"{ScannerManifestPayloadTag}\nsoftwareVersion={softwareVersion}\ncommit={commit.ToLowerInvariant()}\n"
            + $"scannerManifestSha256={scannerManifestSha256.ToLowerInvariant()}\n");
    }

    /// <summary>Signs the scanner manifest digest of a release with a private P-256 key.</summary>
    public static AgentReleaseSignatureDto SignScannerManifest(
        ECDsa privateKey, string softwareVersion, string commit, string scannerManifestSha256)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        return SignPayload(privateKey, ScannerManifestPayload(softwareVersion, commit, scannerManifestSha256));
    }

    /// <summary>The identifier of a public key: the first 32 hexadecimal digits of the SHA-256 of its DER
    /// SubjectPublicKeyInfo.</summary>
    public static string KeyId(ReadOnlySpan<byte> subjectPublicKeyInfo) =>
        Convert.ToHexStringLower(SHA256.HashData(subjectPublicKeyInfo))[..32];

    /// <summary>Whether the key is an ECDSA public key on the NIST P-256 curve, the only one this scheme accepts. Any
    /// other curve, another key type or an unparsable key is refused.</summary>
    public static bool TryImportPublicKey(ReadOnlySpan<byte> subjectPublicKeyInfo, out ECDsa? key)
    {
        key = null;
        var candidate = ECDsa.Create();
        try
        {
            candidate.ImportSubjectPublicKeyInfo(subjectPublicKeyInfo, out _);
            if (candidate.ExportParameters(includePrivateParameters: false).Curve.Oid.Value != CurveOid)
            {
                candidate.Dispose();
                return false;
            }
            key = candidate;
            return true;
        }
        catch (CryptographicException)
        {
            candidate.Dispose();
            return false;
        }
    }

    /// <summary>Signs one archive with a private P-256 key. The caller passes the size and SHA-256 it has itself
    /// measured on the file it is signing, never values read from the manifest.</summary>
    public static AgentReleaseSignatureDto Sign(
        ECDsa privateKey, string softwareVersion, string commit, AgentReleaseArchiveDto archive, long sizeBytes, string sha256)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        ArgumentNullException.ThrowIfNull(archive);
        return SignPayload(
            privateKey, Payload(softwareVersion, commit, archive.Platform, archive.Architecture, archive.FileName, sizeBytes, sha256));
    }

    private static AgentReleaseSignatureDto SignPayload(ECDsa privateKey, byte[] payload)
    {
        var signature = privateKey.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return new AgentReleaseSignatureDto
        {
            Algorithm = Algorithm,
            KeyId = KeyId(privateKey.ExportSubjectPublicKeyInfo()),
            Value = Convert.ToBase64String(signature)
        };
    }
}
