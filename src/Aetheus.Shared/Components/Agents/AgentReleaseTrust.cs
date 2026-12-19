// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;
using System.Text.Json;

namespace Aetheus.Shared.Components.Agents;

/// <summary>
/// The set of public keys whose signature makes an agent archive acceptable (ADR-063), and the check itself. The
/// embedded set is <c>trusted-agent-release-keys.json</c>, compiled into this assembly: it lists the current key and,
/// during a rotation, the next one, so a rotation never strands the fleet. A set with no key accepts no signature: an
/// archive signed by another key, or by any key in a build that embeds none, is refused. <see cref="Verify"/> also
/// answers "not signed" for an archive with no signature; since R-20 (ADR-063 as amended) its callers, the backend's
/// adoption and the agent's self-update, do not call it for such an archive: they accept it on its size and SHA-256
/// and mark it unsigned. Absence is marked, a signature that does not verify is refused.
/// </summary>
public sealed class AgentReleaseTrust
{
    internal const string ResourceSuffix = ".trusted-agent-release-keys.json";

    private static readonly Lazy<AgentReleaseTrust> EmbeddedSet = new(LoadEmbedded);

    private readonly Dictionary<string, byte[]> _keys;

    /// <summary>The trust of <paramref name="subjectPublicKeyInfos"/>, each a DER SubjectPublicKeyInfo of a P-256
    /// key. A key that is not one is a defect of whoever built the set, never skipped.</summary>
    public AgentReleaseTrust(IEnumerable<byte[]> subjectPublicKeyInfos)
    {
        ArgumentNullException.ThrowIfNull(subjectPublicKeyInfos);
        _keys = [];
        foreach (var spki in subjectPublicKeyInfos)
        {
            if (!AgentReleaseSignatureFormat.TryImportPublicKey(spki, out var key))
                throw new InvalidDataException("A trusted agent release key is not an ECDSA P-256 public key.");
            key!.Dispose();
            _keys[AgentReleaseSignatureFormat.KeyId(spki)] = spki;
        }
    }

    /// <summary>The set compiled into this build.</summary>
    public static AgentReleaseTrust Embedded => EmbeddedSet.Value;

    /// <summary>How many keys are trusted.</summary>
    public int Count => _keys.Count;

    /// <summary>The identifiers of the trusted keys.</summary>
    public IReadOnlyCollection<string> KeyIds => _keys.Keys;

    /// <summary>Whether a key with this identifier is trusted.</summary>
    public bool Trusts(string keyId) => _keys.ContainsKey(keyId);

    /// <summary>Reads a key file: <c>{"keys":[{"label":"...","publicKey":"&lt;base64 SubjectPublicKeyInfo&gt;"}]}</c>.
    /// Anything else, an unparsable or duplicated key, throws.</summary>
    public static AgentReleaseTrust FromJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("keys", out var keys)
            || keys.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("The trusted agent release keys file has no keys array.");
        }

        var decoded = keys.EnumerateArray().Select(DecodeKey).ToList();
        var trust = new AgentReleaseTrust(decoded);
        if (trust.Count != decoded.Count)
            throw new InvalidDataException("The trusted agent release keys file lists a key twice.");
        return trust;
    }

    /// <summary>Null when the signature of <paramref name="archive"/> is valid over the release it belongs to and the
    /// bytes <paramref name="sizeBytes"/> and <paramref name="sha256"/> the caller measured on the file it holds (the
    /// manifest's own declarations are not what is verified); otherwise why it is not. Never throws on bad input.</summary>
    public string? Verify(
        string softwareVersion, string commit, AgentReleaseArchiveDto archive, long sizeBytes, string sha256)
    {
        ArgumentNullException.ThrowIfNull(archive);
        if (_keys.Count == 0)
            return "this build embeds no trusted agent release key, so it accepts no archive";
        if (archive.Signature is not { } signature)
            return "the archive is not signed";
        return VerifySignature(
            signature,
            () => AgentReleaseSignatureFormat.Payload(
                softwareVersion, commit, archive.Platform, archive.Architecture, archive.FileName, sizeBytes, sha256),
            "the signature does not match the archive");
    }

    /// <summary>Null when <paramref name="signature"/> is a valid signature, by a trusted key, of the scanner manifest
    /// digest <paramref name="scannerManifestSha256"/> of the release <paramref name="softwareVersion"/> built from
    /// <paramref name="commit"/> (ADR-062, amendment of 2026-12-16); otherwise why it is not. Never throws on bad
    /// input.</summary>
    public string? VerifyScannerManifest(
        string softwareVersion, string commit, string scannerManifestSha256, AgentReleaseSignatureDto? signature)
    {
        if (_keys.Count == 0)
            return "this build embeds no trusted agent release key, so it accepts no signature";
        if (signature is null)
            return "the scanner manifest digest is not signed";
        return VerifySignature(
            signature,
            () => AgentReleaseSignatureFormat.ScannerManifestPayload(softwareVersion, commit, scannerManifestSha256),
            "the signature does not match the scanner manifest digest");
    }

    private string? VerifySignature(AgentReleaseSignatureDto signature, Func<byte[]> payloadOf, string mismatch)
    {
        // A manifest is attacker-controlled JSON: "keyId": null or "value": null deserializes to null in a non-nullable
        // property, and must be a refusal here, never an exception that escapes to a caller loop.
        if (string.IsNullOrEmpty(signature.Algorithm) || string.IsNullOrEmpty(signature.KeyId)
            || string.IsNullOrEmpty(signature.Value))
        {
            return "the signature is incomplete";
        }
        if (!string.Equals(signature.Algorithm, AgentReleaseSignatureFormat.Algorithm, StringComparison.Ordinal))
            return $"unsupported signature algorithm '{signature.Algorithm}'";
        if (!_keys.TryGetValue(signature.KeyId, out var spki))
            return $"the signing key {signature.KeyId} is not trusted by this build";

        var raw = new byte[AgentReleaseSignatureFormat.SignatureLength];
        if (!Convert.TryFromBase64String(signature.Value, raw, out var written) || written != raw.Length)
            return "the signature is malformed";

        byte[] payload;
        try
        {
            payload = payloadOf();
        }
        catch (ArgumentException)
        {
            return "the release fields cannot be signed";
        }

        if (!AgentReleaseSignatureFormat.TryImportPublicKey(spki, out var key))
            return "the trusted key cannot be loaded";
        using (key)
        {
            return key!.VerifyData(payload, raw, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
                ? null
                : mismatch;
        }
    }

    private static byte[] DecodeKey(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object
            || !entry.TryGetProperty("publicKey", out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            throw new InvalidDataException("A trusted agent release key entry has no publicKey.");
        }
        try
        {
            return Convert.FromBase64String(value.GetString()!);
        }
        catch (FormatException)
        {
            throw new InvalidDataException("A trusted agent release key is not valid base64.");
        }
    }

    private static AgentReleaseTrust LoadEmbedded()
    {
        var assembly = typeof(AgentReleaseTrust).Assembly;
        var name = assembly.GetManifestResourceNames().SingleOrDefault(item => item.EndsWith(ResourceSuffix, StringComparison.Ordinal))
            ?? throw new InvalidOperationException("The trusted agent release keys are not embedded in this build.");
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return FromJson(reader.ReadToEnd());
    }
}
