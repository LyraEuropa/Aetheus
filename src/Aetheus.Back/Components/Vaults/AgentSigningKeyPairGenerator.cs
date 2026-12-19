// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aetheus.Back.Components.Vaults;

/// <summary>
/// Generates the ECDSA P-256 key pair that signs agent release archives (ADR-063), in the exact formats
/// <c>scripts/new-agent-signing-key.ps1</c> prints and the verifier reads: the private key as base64 PKCS#8 on one
/// line, the public key as base64 DER SubjectPublicKeyInfo, and the key id as the first 32 lowercase hexadecimal
/// characters of the SHA-256 of that SubjectPublicKeyInfo. The randomness is the platform's
/// (<see cref="ECDsa.Create(ECCurve)"/>), never a hand-rolled source.
/// </summary>
public static class AgentSigningKeyPairGenerator
{
    private static readonly JsonSerializerOptions EntryOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>The key pair as strings. <see cref="PrivateKey"/> is a secret: callers store it in the vault and
    /// never put it in a response or a log.</summary>
    public sealed record KeyPair(
        [property: JsonIgnore] string PrivateKey,
        string PublicKey,
        string KeyId,
        string PublicEntryJson)
    {
        /// <summary>The record's default text would print <see cref="PrivateKey"/>: a log line, an exception message or
        /// a debugger string must never carry it.</summary>
        public override string ToString() => $"KeyPair {{ KeyId = {KeyId}, PrivateKey = *** }}";
    }

    /// <summary>The key id of a public entry (<c>{"label":..., "publicKey":...}</c>), or null when the text is not one.</summary>
    public static string? KeyIdOfPublicEntry(string publicEntryJson)
    {
        try
        {
            var publicKey = JsonSerializer.Deserialize<PublicKeyEntry>(publicEntryJson, EntryOptions)?.PublicKey;
            return string.IsNullOrEmpty(publicKey) ? null : KeyId(Convert.FromBase64String(publicKey));
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            return null;
        }
    }

    /// <summary>The label the script defaults to for a key generated today.</summary>
    public static string DefaultLabel(DateTime utcNow) =>
        FormattableString.Invariant($"agent release key {utcNow:yyyy-MM-dd}");

    /// <summary>Generates a new pair; <paramref name="label"/> goes into <see cref="KeyPair.PublicEntryJson"/>.</summary>
    public static KeyPair Generate(string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pkcs8 = ecdsa.ExportPkcs8PrivateKey();
        try
        {
            var privateKey = Convert.ToBase64String(pkcs8);
            var spki = ecdsa.ExportSubjectPublicKeyInfo();
            var publicKey = Convert.ToBase64String(spki);
            return new KeyPair(privateKey, publicKey, KeyId(spki), PublicEntry(label, publicKey));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs8);
        }
    }

    /// <summary>The identifier a signature carries for this DER SubjectPublicKeyInfo.</summary>
    public static string KeyId(byte[] subjectPublicKeyInfo)
    {
        ArgumentNullException.ThrowIfNull(subjectPublicKeyInfo);
        return Convert.ToHexStringLower(SHA256.HashData(subjectPublicKeyInfo))[..32];
    }

    /// <summary><c>{"label":"...","publicKey":"..."}</c> on one line, the shape of a <c>keys</c> entry of the trusted file.</summary>
    private static string PublicEntry(string label, string publicKey) =>
        JsonSerializer.Serialize(new PublicKeyEntry(label, publicKey), EntryOptions);

    private sealed record PublicKeyEntry(string Label, string PublicKey);
}
