// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aetheus.Back.Components.Vaults;

namespace Aetheus.Back.Tests;

/// <summary>R-23 / ADR-063: the generated pair is byte-compatible with what <c>scripts/new-agent-signing-key.ps1</c> prints
/// and the verifier reads (private key base64 PKCS#8 on one line, public key base64 SubjectPublicKeyInfo, key id = 32 first
/// lowercase hexadecimal characters of the SHA-256 of the SubjectPublicKeyInfo). The verification here is the same one the
/// verifier does (<c>ImportSubjectPublicKeyInfo</c>, the P-256 curve check, <c>VerifyData</c> in IEEE P1363 form), written out
/// because the verifier of the signed archives is not on this branch.</summary>
public class AgentSigningKeyPairTests
{
    private const string P256Oid = "1.2.840.10045.3.1.7";

    [Fact]
    public void PrivateKey_IsOneLineOfBase64Pkcs8_OfAP256Key()
    {
        var pair = AgentSigningKeyPairGenerator.Generate("test key");

        Assert.DoesNotContain('\n', pair.PrivateKey);
        Assert.DoesNotContain('\r', pair.PrivateKey);
        using var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(Convert.FromBase64String(pair.PrivateKey), out _);
        Assert.Equal(P256Oid, key.ExportParameters(includePrivateParameters: false).Curve.Oid.Value);
    }

    [Fact]
    public void PublicKey_IsBase64SubjectPublicKeyInfo_OfTheSameP256Key()
    {
        var pair = AgentSigningKeyPairGenerator.Generate("test key");

        using var publicKey = ECDsa.Create();
        publicKey.ImportSubjectPublicKeyInfo(Convert.FromBase64String(pair.PublicKey), out _);
        Assert.Equal(P256Oid, publicKey.ExportParameters(includePrivateParameters: false).Curve.Oid.Value);

        using var privateKey = ECDsa.Create();
        privateKey.ImportPkcs8PrivateKey(Convert.FromBase64String(pair.PrivateKey), out _);
        Assert.Equal(pair.PublicKey, Convert.ToBase64String(privateKey.ExportSubjectPublicKeyInfo()));
    }

    /// <summary>The proof that matters: what the private key signs, the public key verifies; another key does not.</summary>
    [Fact]
    public void PrivateKeySigns_AndThePublicKeyVerifies()
    {
        var pair = AgentSigningKeyPairGenerator.Generate("test key");
        var payload = Encoding.UTF8.GetBytes("aetheus-agent-release-signature-v1\nsoftwareVersion=1.0.0\n");

        using var signer = ECDsa.Create();
        signer.ImportPkcs8PrivateKey(Convert.FromBase64String(pair.PrivateKey), out _);
        var signature = signer.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        Assert.Equal(64, signature.Length);

        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(Convert.FromBase64String(pair.PublicKey), out _);
        Assert.True(verifier.VerifyData(payload, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        var other = AgentSigningKeyPairGenerator.Generate("another key");
        using var stranger = ECDsa.Create();
        stranger.ImportSubjectPublicKeyInfo(Convert.FromBase64String(other.PublicKey), out _);
        Assert.False(stranger.VerifyData(payload, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    [Fact]
    public void KeyId_IsTheFirst32LowercaseHexCharactersOfTheSha256OfTheSubjectPublicKeyInfo()
    {
        var pair = AgentSigningKeyPairGenerator.Generate("test key");

        var expected = Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(pair.PublicKey))).ToLowerInvariant()[..32];
        Assert.Equal(expected, pair.KeyId);
        Assert.Matches("^[0-9a-f]{32}$", pair.KeyId);
    }

    /// <summary>The entry is what goes in the <c>keys</c> array of the trusted file: <c>{"label":..., "publicKey":...}</c> on one line,
    /// readable the way the trust loader reads it, and carrying the public key only.</summary>
    [Fact]
    public void PublicEntry_HasTheShapeOfAKeysEntry_AndHoldsNoPrivateKey()
    {
        var pair = AgentSigningKeyPairGenerator.Generate("agent release key 2026-11-17");

        Assert.DoesNotContain('\n', pair.PublicEntryJson);
        Assert.StartsWith("{\"label\":\"agent release key 2026-11-17\",\"publicKey\":\"", pair.PublicEntryJson, StringComparison.Ordinal);
        Assert.DoesNotContain(pair.PrivateKey, pair.PublicEntryJson, StringComparison.Ordinal);

        using var file = JsonDocument.Parse($"{{\"keys\":[{pair.PublicEntryJson}]}}");
        var entry = file.RootElement.GetProperty("keys")[0];
        Assert.Equal(["label", "publicKey"], entry.EnumerateObject().Select(property => property.Name));
        Assert.Equal(pair.PublicKey, entry.GetProperty("publicKey").GetString());
        // A '+' of the base64 stays a '+' (no +), exactly as the script prints it.
        Assert.Contains(pair.PublicKey, pair.PublicEntryJson, StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultLabel_IsTheScriptsDefault()
    {
        Assert.Equal("agent release key 2026-11-17", AgentSigningKeyPairGenerator.DefaultLabel(new DateTime(2026, 11, 17, 23, 59, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void EveryPairIsNew()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var attempt = 0; attempt < 20; attempt++)
            Assert.True(keys.Add(AgentSigningKeyPairGenerator.Generate("k").PrivateKey));
    }

    /// <summary>A record prints every member in its <c>ToString()</c>: a log line, an exception message or a serializer must
    /// never carry the private key.</summary>
    [Fact]
    public void KeyPair_NeverPrintsOrSerializesThePrivateKey()
    {
        var pair = AgentSigningKeyPairGenerator.Generate("k");

        Assert.DoesNotContain(pair.PrivateKey, pair.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(pair.PrivateKey, $"{pair}", StringComparison.Ordinal);
        Assert.Contains(pair.KeyId, pair.ToString(), StringComparison.Ordinal);
        var json = JsonSerializer.Serialize(pair);
        Assert.DoesNotContain(pair.PrivateKey, json, StringComparison.Ordinal);
        Assert.DoesNotContain("PrivateKey", json, StringComparison.Ordinal);
    }

    [Fact]
    public void KeyIdOfPublicEntry_GivesTheKeyIdOfTheEntry_AndNullForAnythingElse()
    {
        var pair = AgentSigningKeyPairGenerator.Generate("k");

        Assert.Equal(pair.KeyId, AgentSigningKeyPairGenerator.KeyIdOfPublicEntry(pair.PublicEntryJson));
        Assert.Null(AgentSigningKeyPairGenerator.KeyIdOfPublicEntry("not json"));
        Assert.Null(AgentSigningKeyPairGenerator.KeyIdOfPublicEntry("{\"label\":\"x\"}"));
        Assert.Null(AgentSigningKeyPairGenerator.KeyIdOfPublicEntry("{\"label\":\"x\",\"publicKey\":\"%%%\"}"));
    }

    [Fact]
    public void Generate_RefusesAnEmptyLabel()
    {
        Assert.Throws<ArgumentException>(() => AgentSigningKeyPairGenerator.Generate(" "));
    }
}
