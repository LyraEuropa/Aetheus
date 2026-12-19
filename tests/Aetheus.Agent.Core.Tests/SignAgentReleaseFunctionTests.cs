// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aetheus.Agent.Core.Functions;
using Aetheus.Tests.Shared;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// ADR-063: the <c>sign-agent-release</c> function, run through the real executor against a real release directory. It
/// signs what it measured with the key of the vault variable, leaves the key in no file and no log line, and refuses
/// before it signs anything: no key, a key that is not a P-256 key, a key the trusted keys file does not list, an
/// archive that is not what its manifest declares. The proof of the whole chain (this output accepted by the backend
/// catalog and by the agent) is in the backend tests.
/// </summary>
public sealed class SignAgentReleaseFunctionTests : IDisposable
{
    private const string Release = ".pipeline-artifacts/agent-release";
    private const string Version = "1.7.42";
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private const string KeysPath = SignAgentReleaseFunction.DefaultTrustedKeys;
    private const string ScannerManifestSha256 = "167ba8615b9bd3e8cd1fbe38b072c2fed740a9eb01d6427e664381118c6bad92";

    private readonly FunctionTestHarness _harness = new("aetheus-sign-agent");
    private readonly AgentReleaseTestKey _key = new();
    private readonly Dictionary<string, string> _parameters = new(StringComparer.Ordinal) { ["directory"] = Release };
    private readonly Dictionary<string, string> _env = new(StringComparer.Ordinal);
    private readonly byte[] _linux = "linux archive bytes"u8.ToArray();
    private readonly byte[] _windows = "windows archive bytes"u8.ToArray();

    public SignAgentReleaseFunctionTests()
    {
        _env[SignAgentReleaseFunction.DefaultKeyVariable] = _key.PrivateKeyBase64;
        _harness.Write(Path.Combine("ws", KeysPath), _key.TrustedKeysJson);
        WriteRelease();
    }

    public void Dispose()
    {
        _key.Dispose();
        _harness.Dispose();
    }

    private string ReleaseDirectory => Path.Combine(_harness.Workspace, Release);

    private string ManifestPath => Path.Combine(ReleaseDirectory, "agent-release-manifest.json");

    private void WriteRelease()
    {
        Directory.CreateDirectory(ReleaseDirectory);
        File.WriteAllBytes(Path.Combine(ReleaseDirectory, "aetheus-agent-linux-x64-v1.7.42.tar.gz"), _linux);
        File.WriteAllBytes(Path.Combine(ReleaseDirectory, "aetheus-agent-windows-x64-v1.7.42.zip"), _windows);
        var manifest = new JsonObject
        {
            ["softwareVersion"] = Version,
            ["protocolVersion"] = 2,
            ["commit"] = Commit,
            ["scannerManifestSha256"] = ScannerManifestSha256,
            ["archives"] = new JsonArray(
                Archive("linux", "aetheus-agent-linux-x64-v1.7.42.tar.gz", _linux),
                Archive("windows", "aetheus-agent-windows-x64-v1.7.42.zip", _windows))
        };
        File.WriteAllText(ManifestPath, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static JsonObject Archive(string platform, string fileName, byte[] bytes) => new()
    {
        ["platform"] = platform,
        ["architecture"] = "x64",
        ["fileName"] = fileName,
        ["sizeBytes"] = bytes.Length,
        ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes))
    };

    private Task<(Executors.ExecutorResult Result, Dictionary<string, string> Variables)> RunAsync()
    {
        _env[PipelineFunctionVariables.ParametersJson] = JsonSerializer.Serialize(_parameters);
        return _harness.RunAsync(new SignAgentReleaseFunction(), _env);
    }

    private async Task<string> FailureAsync()
    {
        var (result, _) = await RunAsync();
        Assert.Equal(PipelineFunctionOperationExecutor.FunctionError, result.FailureCode);
        Assert.StartsWith("Function 'sign-agent-release' failed: ", result.FailureReason);
        return result.FailureReason!["Function 'sign-agent-release' failed: ".Length..];
    }

    [Fact]
    public async Task EveryArchive_IsSigned_AndTheSignaturesVerifyOverTheFilesOnDisk()
    {
        var (result, _) = await RunAsync();

        Assert.Equal(0, result.ExitCode);
        var manifest = JsonSerializer.Deserialize<AgentReleaseManifestDto>(
            File.ReadAllText(ManifestPath), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(2, manifest.Archives.Count);
        foreach (var archive in manifest.Archives)
        {
            var bytes = File.ReadAllBytes(Path.Combine(ReleaseDirectory, archive.FileName));
            Assert.Null(_key.Trust.Verify(
                manifest.SoftwareVersion, manifest.Commit, archive, bytes.LongLength, Convert.ToHexStringLower(SHA256.HashData(bytes))));
            Assert.Equal(_key.KeyId, archive.Signature!.KeyId);
        }
    }

    /// <summary>ADR-062, amendment of 2026-12-16: the scanner manifest digest is signed bound to the version and the
    /// commit; a digest changed after signing, or the signature replayed on another release, no longer verifies.</summary>
    [Fact]
    public async Task TheScannerManifestDigest_IsSigned_AndTamperingItBreaksTheSignature()
    {
        var (result, _) = await RunAsync();

        Assert.Equal(0, result.ExitCode);
        var manifest = JsonSerializer.Deserialize<AgentReleaseManifestDto>(
            File.ReadAllText(ManifestPath), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var signature = manifest.ScannerManifestSignature;
        Assert.NotNull(signature);
        Assert.Equal(_key.KeyId, signature.KeyId);
        Assert.Null(_key.Trust.VerifyScannerManifest(Version, Commit, ScannerManifestSha256, signature));
        var tampered = "0" + ScannerManifestSha256[1..];
        Assert.Equal("the signature does not match the scanner manifest digest",
            _key.Trust.VerifyScannerManifest(Version, Commit, tampered, signature));
        Assert.Equal("the signature does not match the scanner manifest digest",
            _key.Trust.VerifyScannerManifest("1.7.43", Commit, ScannerManifestSha256, signature));
        Assert.Equal("the scanner manifest digest is not signed",
            _key.Trust.VerifyScannerManifest(Version, Commit, ScannerManifestSha256, null));
        Assert.Contains(_harness.Log, entry => entry.Line.Contains("scanner manifest digest is signed", StringComparison.Ordinal));
    }

    /// <summary>A release built from a commit before the amendment declares no digest: still signed, never refused (an
    /// old commit stays publishable by this signer), and the log says its scanner manifest stays unknown.</summary>
    [Fact]
    public async Task AManifestWithoutTheScannerManifestDigest_IsSignedAsBefore_AndSaysItStaysUnknown()
    {
        var unsigned = JsonNode.Parse(File.ReadAllText(ManifestPath))!.AsObject();
        unsigned.Remove("scannerManifestSha256");
        File.WriteAllText(ManifestPath, unsigned.ToJsonString());

        var (result, _) = await RunAsync();

        Assert.Equal(0, result.ExitCode);
        var manifest = JsonNode.Parse(File.ReadAllText(ManifestPath))!.AsObject();
        Assert.False(manifest.ContainsKey("scannerManifestSignature"));
        Assert.NotNull(manifest["archives"]![0]!["signature"]);
        Assert.Contains(_harness.Log, entry => entry.Line.Contains("treats its scanner manifest as unknown", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ABCDEF")]
    [InlineData("167BA8615B9BD3E8CD1FBE38B072C2FED740A9EB01D6427E664381118C6BAD92")]
    public async Task AScannerManifestDigestThatIsNotALowercaseSha256_IsRefused_AndNothingIsSigned(string digest)
    {
        var manifest = JsonNode.Parse(File.ReadAllText(ManifestPath))!.AsObject();
        manifest["scannerManifestSha256"] = digest;
        File.WriteAllText(ManifestPath, manifest.ToJsonString());

        Assert.Contains("is not a lowercase SHA-256", await FailureAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain("signature", File.ReadAllText(ManifestPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheRestOfTheManifest_IsKept_AndNothingElseIsLeftInTheDirectory()
    {
        await RunAsync();

        var manifest = JsonNode.Parse(File.ReadAllText(ManifestPath))!.AsObject();
        Assert.Equal(Version, (string?)manifest["softwareVersion"]);
        Assert.Equal(2, (int?)manifest["protocolVersion"]);
        Assert.Equal(Commit, (string?)manifest["commit"]);
        Assert.Equal(3, Directory.GetFiles(ReleaseDirectory).Length);
    }

    [Fact]
    public async Task ThePrivateKey_IsInNoLogLine_AndInNoFileOfTheWorkspace()
    {
        await RunAsync();

        Assert.DoesNotContain(_harness.Log, entry => entry.Line.Contains(_key.PrivateKeyBase64, StringComparison.Ordinal));
        Assert.Contains(_harness.Log, entry => entry.Line.Contains($"signed with key {_key.KeyId}", StringComparison.Ordinal));
        foreach (var file in Directory.EnumerateFiles(_harness.Root, "*", SearchOption.AllDirectories))
        {
            if (!file.EndsWith(".tar.gz", StringComparison.Ordinal) && !file.EndsWith(".zip", StringComparison.Ordinal))
                Assert.DoesNotContain(_key.PrivateKeyBase64, File.ReadAllText(file), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task WithoutTheVariable_ItFailsNamingIt_AndSignsNothing()
    {
        _env.Remove(SignAgentReleaseFunction.DefaultKeyVariable);
        var before = File.ReadAllText(ManifestPath);

        var failure = await FailureAsync();

        Assert.Contains("AGENT_SIGNING_PRIVATE_KEY is not set", failure, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(ManifestPath));
    }

    [Theory]
    [InlineData("this-is-not-a-key")]
    [InlineData("AAAA")]
    public async Task AValueThatIsNotAPrivateKey_IsRefused_WithoutEchoingIt(string value)
    {
        _env[SignAgentReleaseFunction.DefaultKeyVariable] = value;

        var failure = await FailureAsync();

        Assert.Contains("is not a base64 PKCS#8 ECDSA P-256 private key", failure, StringComparison.Ordinal);
        Assert.DoesNotContain(value, failure.Replace("AGENT_SIGNING_PRIVATE_KEY", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AP384Key_IsRefused()
    {
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        _env[SignAgentReleaseFunction.DefaultKeyVariable] = Convert.ToBase64String(p384.ExportPkcs8PrivateKey());

        Assert.Contains("is not an ECDSA P-256 private key", await FailureAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AKeyTheTrustedKeysFileDoesNotList_IsRefused_BecauseTheAgentWouldRefuseEveryArchive()
    {
        using var unlisted = new AgentReleaseTestKey();
        _env[SignAgentReleaseFunction.DefaultKeyVariable] = unlisted.PrivateKeyBase64;
        var before = File.ReadAllText(ManifestPath);

        var failure = await FailureAsync();

        Assert.Contains($"({unlisted.KeyId}) is not listed in {KeysPath}", failure, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(ManifestPath));
    }

    [Fact]
    public async Task ATrustedKeysFileThatListsNoKey_IsRefused_LikeTheOneShippedBeforeTheFirstKeyExists()
    {
        _harness.Write(Path.Combine("ws", KeysPath), """{"keys":[]}""");

        Assert.Contains("lists no trusted key", await FailureAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnArchiveThatIsNotWhatTheManifestDeclares_StopsEverything_BeforeTheFirstSignature()
    {
        File.WriteAllBytes(Path.Combine(ReleaseDirectory, "aetheus-agent-windows-x64-v1.7.42.zip"), "swapped"u8.ToArray());
        var before = File.ReadAllText(ManifestPath);

        var failure = await FailureAsync();

        Assert.Contains("does not match the size and SHA-256 its manifest declares", failure, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(ManifestPath));
    }

    [Fact]
    public async Task AMissingArchive_IsRefused()
    {
        File.Delete(Path.Combine(ReleaseDirectory, "aetheus-agent-linux-x64-v1.7.42.tar.gz"));

        Assert.Contains("is missing", await FailureAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADirectoryOutsideTheWorkspace_IsRefused()
    {
        _parameters["directory"] = "../elsewhere";

        Assert.Contains("must stay inside the workspace", await FailureAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckOnly_ProvesTheKeyIsUsable_WithoutReadingOrChangingTheRelease()
    {
        _parameters.Remove("directory");
        _parameters["check_only"] = "true";
        var before = File.ReadAllText(ManifestPath);

        var (result, _) = await RunAsync();

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(before, File.ReadAllText(ManifestPath));
        Assert.Contains(_harness.Log, entry => entry.Line.Contains($"signing key {_key.KeyId} is present", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CheckOnly_StillRefusesAMissingKey()
    {
        _parameters["check_only"] = "true";
        _env.Remove(SignAgentReleaseFunction.DefaultKeyVariable);

        Assert.Contains("is not set", await FailureAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANamedVariable_ReplacesTheDefaultOne()
    {
        _env.Remove(SignAgentReleaseFunction.DefaultKeyVariable);
        _env["OTHER_RELEASE_SIGNING_KEY"] = _key.PrivateKeyBase64;
        _parameters["key_variable"] = "OTHER_RELEASE_SIGNING_KEY";

        var (result, _) = await RunAsync();

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("signature", File.ReadAllText(ManifestPath), StringComparison.Ordinal);
    }

    [Fact]
    public void TheFunction_IsInTheCatalog_AndInTheSetTheAgentRuns()
    {
        Assert.NotNull(PipelineFunctionCatalog.Find("sign-agent-release"));
        Assert.Contains(PipelineFunctions.CreateAll(), function => function.Name == "sign-agent-release");
        Assert.Equal("sign-agent-release", new SignAgentReleaseFunction().Name);
    }
}
