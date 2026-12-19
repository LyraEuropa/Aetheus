// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;
using System.Text.Json;
using Aetheus.Agent.Core.Functions;
using Aetheus.Tests.Shared;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// ADR-063: the signature scheme itself. What is signed (release, file and bytes), what a verifier refuses, and the key
/// sets: a set with no key trusts nothing, a key that is not a P-256 public key is a defect, never skipped.
/// </summary>
public sealed class AgentReleaseSignatureTests : IDisposable
{
    private const string Version = "1.7.42";
    private const string Commit = "ABCDEF0123456789abcdef0123456789ABCDEF01";

    private readonly AgentReleaseTestKey _key = new();
    private readonly byte[] _bytes = "the archive"u8.ToArray();

    public void Dispose() => _key.Dispose();

    private static AgentReleaseArchiveDto Entry(byte[] bytes) => new()
    {
        Platform = "linux",
        Architecture = "x64",
        FileName = "aetheus-agent-linux-x64-v1.7.42.tar.gz",
        SizeBytes = bytes.LongLength,
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes))
    };

    private AgentReleaseArchiveDto Signed() => _key.Sign(Entry(_bytes), Version, Commit, _bytes);

    private string? Verify(AgentReleaseArchiveDto archive, byte[]? bytes = null, string version = Version, string commit = Commit)
    {
        var measured = bytes ?? _bytes;
        return _key.Trust.Verify(version, commit, archive, measured.LongLength, Convert.ToHexStringLower(SHA256.HashData(measured)));
    }

    [Fact]
    public void ThePayload_IsTheDocumentedText_WithLowercaseCommitAndSha()
    {
        var payload = AgentReleaseSignatureFormat.Payload(
            "1.7.42", "ABCDEF", "linux", "x64", "a.tar.gz", 12, "FFEE");

        Assert.Equal(
            "aetheus-agent-release-signature-v1\nsoftwareVersion=1.7.42\ncommit=abcdef\nplatform=linux\narchitecture=x64\n"
            + "fileName=a.tar.gz\nsizeBytes=12\nsha256=ffee\n",
            System.Text.Encoding.UTF8.GetString(payload));
    }

    [Theory]
    [InlineData("1.7\n42")]
    [InlineData("1.7\r42")]
    [InlineData("")]
    public void ThePayload_RefusesAFieldThatCouldForgeAnother(string version) =>
        Assert.Throws<ArgumentException>(() =>
            AgentReleaseSignatureFormat.Payload(version, "abc", "linux", "x64", "a.tar.gz", 1, "ff"));

    [Fact]
    public void AnHonestSignature_Verifies_AndTheCommitIsComparedWithoutRegardToCase()
    {
        var archive = Signed();

        Assert.Null(Verify(archive));
        Assert.Null(Verify(archive, commit: Commit.ToLowerInvariant()));
        Assert.Equal("ecdsa-p256-sha256", archive.Signature!.Algorithm);
        Assert.Equal(_key.KeyId, archive.Signature.KeyId);
        Assert.Equal(AgentReleaseSignatureFormat.SignatureLength, Convert.FromBase64String(archive.Signature.Value).Length);
    }

    [Fact]
    public void ADifferentFile_IsRefused()
    {
        var archive = Signed();

        Assert.NotNull(Verify(archive, bytes: "the archive!"u8.ToArray()));
        Assert.NotNull(Verify(archive, bytes: []));
    }

    [Theory]
    [InlineData("version")]
    [InlineData("commit")]
    [InlineData("platform")]
    [InlineData("architecture")]
    [InlineData("fileName")]
    public void AnotherReleaseIdentity_IsRefused(string field)
    {
        var archive = Signed();

        var refusal = field switch
        {
            "version" => Verify(archive, version: "1.7.43"),
            "commit" => Verify(archive, commit: new string('1', 40)),
            "platform" => Verify(archive with { Platform = "windows" }),
            "architecture" => Verify(archive with { Architecture = "arm64" }),
            _ => Verify(archive with { FileName = "other.tar.gz" })
        };

        Assert.Equal("the signature does not match the archive", refusal);
    }

    [Fact]
    public void ASignatureWithoutAKeyOfTheSet_NoSignature_OrNoKeyAtAll_IsRefusedWithItsReason()
    {
        var archive = Signed();
        using var other = new AgentReleaseTestKey();
        var hash = Convert.ToHexStringLower(SHA256.HashData(_bytes));

        Assert.Equal("the archive is not signed", Verify(archive with { Signature = null }));
        Assert.Equal(
            $"the signing key {_key.KeyId} is not trusted by this build",
            other.Trust.Verify(Version, Commit, archive, _bytes.LongLength, hash));
        Assert.Equal(
            "this build embeds no trusted agent release key, so it accepts no archive",
            new AgentReleaseTrust([]).Verify(Version, Commit, archive, _bytes.LongLength, hash));
    }

    [Fact]
    public void Rotation_BothTheCurrentAndTheNextKeyVerify_AndRemovingOneRefusesItsArchives()
    {
        using var next = new AgentReleaseTestKey();
        var both = new AgentReleaseTrust([_key.PublicKey, next.PublicKey]);
        var signedByCurrent = Signed();
        var signedByNext = next.Sign(Entry(_bytes), Version, Commit, _bytes);
        var hash = Convert.ToHexStringLower(SHA256.HashData(_bytes));

        Assert.Equal(2, both.Count);
        Assert.Null(both.Verify(Version, Commit, signedByCurrent, _bytes.LongLength, hash));
        Assert.Null(both.Verify(Version, Commit, signedByNext, _bytes.LongLength, hash));

        var onlyNext = next.Trust;
        Assert.NotNull(onlyNext.Verify(Version, Commit, signedByCurrent, _bytes.LongLength, hash));
        Assert.Null(onlyNext.Verify(Version, Commit, signedByNext, _bytes.LongLength, hash));
    }

    [Fact]
    public void AKeyThatIsNotAP256PublicKey_IsADefectOfTheSet_NeverSkipped()
    {
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using var rsa = RSA.Create(2048);

        Assert.Throws<InvalidDataException>(() => new AgentReleaseTrust([p384.ExportSubjectPublicKeyInfo()]));
        Assert.Throws<InvalidDataException>(() => new AgentReleaseTrust([rsa.ExportSubjectPublicKeyInfo()]));
        Assert.Throws<InvalidDataException>(() => new AgentReleaseTrust([[1, 2, 3]]));
    }

    [Fact]
    public void TheKeysFile_IsParsedStrictly()
    {
        var parsed = AgentReleaseTrust.FromJson(_key.TrustedKeysJson);
        Assert.Equal([_key.KeyId], parsed.KeyIds);
        Assert.Equal(0, AgentReleaseTrust.FromJson("""{"keys":[]}""").Count);

        Assert.Throws<InvalidDataException>(() => AgentReleaseTrust.FromJson("{}"));
        Assert.Throws<InvalidDataException>(() => AgentReleaseTrust.FromJson("""{"keys":[{"label":"x"}]}"""));
        Assert.Throws<InvalidDataException>(() => AgentReleaseTrust.FromJson("""{"keys":[{"publicKey":"%%%"}]}"""));
        var twice = Convert.ToBase64String(_key.PublicKey);
        Assert.Throws<InvalidDataException>(() => AgentReleaseTrust.FromJson($$"""{"keys":[{"publicKey":"{{twice}}"},{"publicKey":"{{twice}}"}]}"""));
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => AgentReleaseTrust.FromJson("not json"));
    }

    [Theory]
    [InlineData("algorithm")]
    [InlineData("keyId")]
    [InlineData("value")]
    public void ASignatureWithAJsonNullField_IsRefusedWithAReason_NeverAnException(string nulled)
    {
        // As a hostile manifest arrives: "keyId": null in a non-nullable property deserializes to null.
        var honest = Signed().Signature!;
        var json = JsonSerializer.Serialize(new
        {
            platform = "linux",
            architecture = "x64",
            fileName = "aetheus-agent-linux-x64-v1.7.42.tar.gz",
            sizeBytes = _bytes.LongLength,
            sha256 = Convert.ToHexStringLower(SHA256.HashData(_bytes)),
            signature = new
            {
                algorithm = nulled == "algorithm" ? null : honest.Algorithm,
                keyId = nulled == "keyId" ? null : honest.KeyId,
                value = nulled == "value" ? null : honest.Value
            }
        });
        var archive = JsonSerializer.Deserialize<AgentReleaseArchiveDto>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        Assert.Equal("the signature is incomplete", Verify(archive));
    }

    [Fact]
    public void TheSetEmbeddedInTheAssembly_Loads_AndIsTheFileTheSignerChecksTheKeyAgainst()
    {
        var embedded = AgentReleaseTrust.Embedded;
        var onDisk = File.ReadAllText(Path.Combine(RepositoryScan.Root, SignAgentReleaseFunction.DefaultTrustedKeys));

        Assert.Equal(AgentReleaseTrust.FromJson(onDisk).KeyIds.Order(), embedded.KeyIds.Order());
    }
}
