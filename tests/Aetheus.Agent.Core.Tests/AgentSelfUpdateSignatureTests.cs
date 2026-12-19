// SPDX-License-Identifier: EUPL-1.2
using System.IO.Compression;
using System.Net;
using Aetheus.Agent.Core.Configuration;
using Aetheus.Agent.Core.Executors;
using Aetheus.Agent.Core.Operations;
using Aetheus.Agent.Core.Services;
using Aetheus.Shared.Components.Servers;
using Aetheus.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// ADR-063: the agent installs a signed archive only when its ECDSA signature is by a key it trusts, made over this
/// release and these bytes; since R-20 an archive with no signature at all is installed, marked unsigned, on its size
/// and SHA-256 alone. Each test serves a release through the real executor, the real resolver and the real
/// signature check, and what departs from the honest, signed release is the only thing that changes: an unsigned
/// manifest (installed), an archive swapped after signing, a damaged signature, a key the build does not trust, a signature of
/// another version or file, a build that trusts nothing, the former path without a manifest. A refusal never reaches
/// extraction, and the refused archive is deleted.
/// </summary>
[Collection(ProcessSpawningTestCollection.Name)]
public sealed class AgentSelfUpdateSignatureTests : IDisposable
{
    private readonly string _workDir = Directory.CreateTempSubdirectory("agent-signature-test-").FullName;
    private readonly IServerApiClient _api = Substitute.For<IServerApiClient>();
    private readonly AgentState _state = new() { ServerId = 7 };
    private readonly AgentReleaseTestKey _trusted = new();
    private readonly byte[] _archive = ZipOf(("Aetheus.Agent.Windows.exe", "new-agent"), ("dependency.dll", "new-dependency"));

    public void Dispose()
    {
        _trusted.Dispose();
        TestDirectories.Delete(_workDir);
    }

    private AgentSelfUpdateOperationExecutor Build(
        ReleaseServing serving, AgentReleaseTrust? trust = null, string? runningVersion = null)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ =>
            new HttpClient(new SignedAgentReleaseHandler(_archive, _trusted, serving)));
        return new AgentSelfUpdateOperationExecutor(
            factory,
            Options.Create(new AetheusAgentOptions { WorkDirectory = _workDir, ServerUrl = "https://backend.test" }),
            _api, _state, NullLogger<AgentSelfUpdateOperationExecutor>.Instance)
        {
            TrustOverride = trust ?? _trusted.Trust,
            RunningVersionOverride = runningVersion ?? "1.0.0",
            IsWindowsOverride = serving.Platform == "windows",
            InstallDirectoryOverride = Directory.CreateDirectory(Path.Combine(_workDir, "install")).FullName,
            DetachedLaunchOverride = (_, _) => { }
        };
    }

    private async Task<(ExecutorResult Result, List<string> Output)> RunAsync(
        AgentSelfUpdateOperationExecutor sut, bool withTargetVersion = true)
    {
        var output = new List<string>();
        var env = withTargetVersion
            ? new Dictionary<string, string> { ["AETHEUS_AGENT_TARGET_VERSION"] = SignedAgentReleaseHandler.Version }
            : new Dictionary<string, string>();
        var result = await sut.ExecuteAsync(
            OperationKind.AgentSelfUpdate, "", env, 60,
            (line, _) => { lock (output) output.Add(line); return Task.CompletedTask; },
            TestContext.Current.CancellationToken);
        return (result, output);
    }

    private static byte[] ZipOf(params (string Name, string Content)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(content);
            }
        }
        return buffer.ToArray();
    }

    private async Task AssertPhaseAsync(AgentUpdatePhase phase, string? message = null) =>
        await _api.Received().ReportUpdateProgressAsync(
            7,
            Arg.Is<AgentUpdateProgressReport>(report => report.Phase == phase && (message == null || report.Message == message)),
            Arg.Any<CancellationToken>());

    private async Task AssertPhaseNeverAsync(AgentUpdatePhase phase) =>
        await _api.DidNotReceive().ReportUpdateProgressAsync(
            7, Arg.Is<AgentUpdateProgressReport>(report => report.Phase == phase), Arg.Any<CancellationToken>());

    private string StagedArchive(string platform) =>
        Path.Combine(_workDir, ".agent-update", SignedAgentReleaseHandler.FileNameOf(platform));

    [Fact]
    public async Task ASignedArchive_IsInstalled_AndTheLogSaysWhichKeyVerifiedIt()
    {
        var (result, output) = await RunAsync(Build(new ReleaseServing { Platform = "windows" }));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains($"Release signature verified (key {_trusted.KeyId}).", output);
        await AssertPhaseAsync(AgentUpdatePhase.LaunchingUpdater);
    }

    [Fact]
    public async Task AnUnsignedRelease_IsInstalled_WithAWarning_AndTheServerIsToldItWasInstalledUnsigned()
    {
        // R-20 (ADR-063 as amended): absence of signature is marked, not refused.
        var (result, output) = await RunAsync(Build(new ReleaseServing { Platform = "windows", Unsigned = true }));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(output, line => line.Contains("is NOT SIGNED: it is installed unsigned", StringComparison.Ordinal));
        Assert.DoesNotContain(output, line => line.Contains("Release signature verified", StringComparison.Ordinal));
        await AssertPhaseAsync(AgentUpdatePhase.Extracting, "release archive unsigned: installed without signature");
        await _api.Received().ReportUpdateProgressAsync(
            7,
            Arg.Is<AgentUpdateProgressReport>(report => report.Phase == AgentUpdatePhase.LaunchingUpdater && report.InstalledUnsigned),
            Arg.Any<CancellationToken>());
        await AssertPhaseNeverAsync(AgentUpdatePhase.Failed);
    }

    [Fact]
    public async Task AnUnsignedRelease_IsInstalled_EvenByABuildThatTrustsNoKey()
    {
        var (result, _) = await RunAsync(
            Build(new ReleaseServing { Platform = "windows", Unsigned = true }, new AgentReleaseTrust([])));

        Assert.Equal(0, result.ExitCode);
        await AssertPhaseAsync(AgentUpdatePhase.LaunchingUpdater);
    }

    [Fact]
    public async Task ASignedRelease_IsNeverReportedUnsigned()
    {
        var (result, _) = await RunAsync(Build(new ReleaseServing { Platform = "windows" }));

        Assert.Equal(0, result.ExitCode);
        await _api.DidNotReceive().ReportUpdateProgressAsync(
            7, Arg.Is<AgentUpdateProgressReport>(report => report.InstalledUnsigned), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnUnsignedArchiveWhoseBytesAreNotTheDeclaredOnes_IsRefused_AndDeleted()
    {
        // The check hashes the file on disk itself: an unsigned archive is accepted on the manifest's size and SHA-256 only.
        var path = await WriteStagedArchiveAsync();
        var release = UnsignedRelease(new string('a', 64));
        var output = new List<string>();

        var outcome = await new AgentReleaseSignatureCheck(_trusted.Trust).VerifyAsync(
            release, path, (line, _) => { output.Add(line); return Task.CompletedTask; }, TestContext.Current.CancellationToken);

        Assert.Equal(AgentReleaseSignatureOutcome.IntegrityMismatch, outcome);
        Assert.False(File.Exists(path));
        Assert.Contains(output, line => line.Contains("unsigned agent archive unsigned.zip on disk", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnUnsignedArchiveWhoseBytesAreTheDeclaredOnes_IsAccepted_AsUnsigned()
    {
        var path = await WriteStagedArchiveAsync();
        var release = UnsignedRelease(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(_archive)));

        var outcome = await new AgentReleaseSignatureCheck(_trusted.Trust).VerifyAsync(
            release, path, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);

        Assert.Equal(AgentReleaseSignatureOutcome.Unsigned, outcome);
        Assert.True(File.Exists(path));
    }

    private async Task<string> WriteStagedArchiveAsync()
    {
        var path = Path.Combine(_workDir, "unsigned.zip");
        await File.WriteAllBytesAsync(path, _archive, TestContext.Current.CancellationToken);
        return path;
    }

    private ResolvedAgentReleaseArchive UnsignedRelease(string declaredSha256) => new(
        SignedAgentReleaseHandler.Version,
        SignedAgentReleaseHandler.Commit,
        new AgentReleaseArchiveDto
        {
            Platform = "windows",
            Architecture = "x64",
            FileName = "unsigned.zip",
            SizeBytes = _archive.LongLength,
            Sha256 = declaredSha256
        });

    [Fact]
    public async Task AnArchiveSwappedAfterSigning_IsRefused_DeletedAndNeverExtracted()
    {
        // The manifest declares the swapped file's own size and SHA-256, so every integrity check passes: only the
        // signature, made over the bytes the pipeline built, tells them apart.
        var swapped = new ReleaseServing { Platform = "windows", SignedBytes = ZipOf(("Aetheus.Agent.Windows.exe", "the pipeline build")) };

        var (result, output) = await RunAsync(Build(swapped));

        Assert.Equal(-1, result.ExitCode);
        Assert.Contains(output, line => line.Contains("the signature does not match the archive", StringComparison.Ordinal));
        await AssertPhaseAsync(AgentUpdatePhase.Failed, "release signature invalid");
        await AssertPhaseNeverAsync(AgentUpdatePhase.Extracting);
        Assert.False(File.Exists(StagedArchive("windows")));
    }

    [Fact]
    public async Task ADamagedSignature_IsRefused()
    {
        var damaged = new ReleaseServing
        {
            Platform = "windows",
            Alter = entry => entry with { Signature = entry.Signature! with { Value = FlipFirstCharacter(entry.Signature.Value) } }
        };

        var (result, output) = await RunAsync(Build(damaged));

        Assert.Equal(-1, result.ExitCode);
        Assert.Contains(output, line => line.Contains("has no valid signature", StringComparison.Ordinal));
        await AssertPhaseNeverAsync(AgentUpdatePhase.Extracting);
    }

    [Theory]
    [InlineData("not base64 !!")]
    [InlineData("AAAA")]
    public async Task AMalformedSignature_IsRefused(string value)
    {
        var malformed = new ReleaseServing
        {
            Platform = "windows",
            Alter = entry => entry with { Signature = entry.Signature! with { Value = value } }
        };

        var (result, output) = await RunAsync(Build(malformed));

        Assert.Equal(-1, result.ExitCode);
        Assert.Contains(output, line => line.Contains("the signature is malformed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnUnsupportedAlgorithm_IsRefused()
    {
        var other = new ReleaseServing
        {
            Platform = "windows",
            Alter = entry => entry with { Signature = entry.Signature! with { Algorithm = "rsa-sha256" } }
        };

        var (result, output) = await RunAsync(Build(other));

        Assert.Equal(-1, result.ExitCode);
        Assert.Contains(output, line => line.Contains("unsupported signature algorithm", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AKeyTheBuildDoesNotTrust_IsRefused_EvenWithAValidSignature()
    {
        using var attacker = new AgentReleaseTestKey();

        var (result, output) = await RunAsync(Build(new ReleaseServing { Platform = "windows", SigningKey = attacker }));

        Assert.Equal(-1, result.ExitCode);
        Assert.Contains(output, line => line.Contains($"The signing key {attacker.KeyId} of the windows-x64 archive is not trusted by this build", StringComparison.Ordinal));
        await AssertPhaseAsync(AgentUpdatePhase.Failed, "release signature invalid");
        // Refused from the manifest alone: nothing of 100 MB is downloaded for a key the build cannot trust.
        await AssertPhaseNeverAsync(AgentUpdatePhase.Downloading);
    }

    [Theory]
    [InlineData("keyId")]
    [InlineData("value")]
    [InlineData("algorithm")]
    public async Task ASignatureWithAJsonNullField_IsRefusedCleanly_NeverAnException(string field)
    {
        var nulled = new ReleaseServing
        {
            Platform = "windows",
            Alter = entry => entry with
            {
                Signature = field switch
                {
                    "keyId" => entry.Signature! with { KeyId = null! },
                    "value" => entry.Signature! with { Value = null! },
                    _ => entry.Signature! with { Algorithm = null! }
                }
            }
        };

        var (result, output) = await RunAsync(Build(nulled));

        Assert.Equal(-1, result.ExitCode);
        Assert.Contains(output, line => line.Contains("incomplete signature", StringComparison.Ordinal));
        Assert.DoesNotContain(output, line => line.Contains("Self-update failed:", StringComparison.Ordinal));
        await AssertPhaseAsync(AgentUpdatePhase.Failed, "release signature invalid");
        await AssertPhaseNeverAsync(AgentUpdatePhase.Downloading);
    }

    [Theory]
    [InlineData("1.0.1119")]
    [InlineData("1.1.0")]
    [InlineData("2.0.0")]
    public async Task AReleaseOlderThanTheRunningAgent_IsRefused_EvenWhenItIsHonestlySigned(string running)
    {
        // Release 1.0.1118, signed by the trusted key, is genuine: only the rule that an agent never goes back refuses it.
        var (result, output) = await RunAsync(Build(new ReleaseServing { Platform = "windows" }, runningVersion: running));

        Assert.Equal(-1, result.ExitCode);
        Assert.Contains(output, line => line.Contains("is older than the running agent", StringComparison.Ordinal));
        await AssertPhaseAsync(AgentUpdatePhase.Failed, "release older than running agent");
        await AssertPhaseNeverAsync(AgentUpdatePhase.Downloading);
    }

    [Theory]
    [InlineData("1.0.1118")]
    [InlineData("1.0.1117")]
    [InlineData("0.9.0")]
    public async Task AReleaseEqualToOrNewerThanTheRunningAgent_IsInstalled(string running)
    {
        var (result, _) = await RunAsync(Build(new ReleaseServing { Platform = "windows" }, runningVersion: running));

        Assert.Equal(0, result.ExitCode);
        await AssertPhaseAsync(AgentUpdatePhase.LaunchingUpdater);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("")]
    public async Task ARunningVersionThatCannotBeRead_RefusesEveryUpdate(string running)
    {
        var (result, _) = await RunAsync(Build(new ReleaseServing { Platform = "windows" }, runningVersion: running));

        Assert.Equal(-1, result.ExitCode);
        await AssertPhaseAsync(AgentUpdatePhase.Failed, "release manifest invalid");
        await AssertPhaseNeverAsync(AgentUpdatePhase.Downloading);
    }

    [Fact]
    public async Task ASignatureMadeForAnotherVersion_IsRefused_SoAnOldSignedArchiveCannotBeReplayed()
    {
        var (result, _) = await RunAsync(Build(new ReleaseServing { Platform = "windows", SignedVersion = "1.0.1000" }));

        Assert.Equal(-1, result.ExitCode);
        await AssertPhaseAsync(AgentUpdatePhase.Failed, "release signature invalid");
    }

    [Fact]
    public async Task ASignatureMadeForAnotherFileName_IsRefused()
    {
        var renamed = new ReleaseServing
        {
            Platform = "windows",
            Alter = entry => entry with { FileName = "aetheus-agent-windows-x64-v1.0.1118.other.zip" }
        };

        var (result, _) = await RunAsync(Build(renamed));

        Assert.Equal(-1, result.ExitCode);
        await AssertPhaseAsync(AgentUpdatePhase.Failed, "release signature invalid");
    }

    [Fact]
    public async Task ABuildThatTrustsNoKey_RefusesEvenAnArchiveSignedByTheKeyItWouldOtherwiseTrust()
    {
        var (result, output) = await RunAsync(Build(new ReleaseServing { Platform = "windows" }, new AgentReleaseTrust([])));

        Assert.Equal(-1, result.ExitCode);
        Assert.Contains(output, line => line.Contains("embeds no trusted agent release key", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheKeysShippedInThisBuild_RefuseAnArchiveSignedByAThrowawayKey()
    {
        // No override: the executor uses the set compiled into the assembly, as in production.
        var sut = Build(new ReleaseServing { Platform = "windows" });
        sut.TrustOverride = null;

        var (result, _) = await RunAsync(sut);

        Assert.Equal(-1, result.ExitCode);
        await AssertPhaseNeverAsync(AgentUpdatePhase.Extracting);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheFormerUpdatePathWithoutAManifest_IsGone_OnEveryPlatform(bool windows)
    {
        var (result, output) = await RunAsync(
            Build(new ReleaseServing { Platform = windows ? "windows" : "linux" }), withTargetVersion: false);

        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("Self-update requires a versioned release manifest.", output);
        await AssertPhaseAsync(AgentUpdatePhase.Failed, "qualified release manifest required");
        await AssertPhaseNeverAsync(AgentUpdatePhase.Downloading);
    }

    // Only meaningful where file modes exist: discovered on Linux, neither run nor counted as skipped elsewhere.
    [PlatformFact("linux")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void TheStagingDirectory_IsOwnerOnly_SoNoOtherUserCanSwapTheArchiveAfterItIsVerified()
    {
        var staging = Path.Combine(_workDir, ".agent-update");

        AgentSelfUpdateFileSystem.PrepareCleanDirectory(staging);

        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(staging));
    }

    private static string FlipFirstCharacter(string value) => (value[0] == 'A' ? 'B' : 'A') + value[1..];
}
