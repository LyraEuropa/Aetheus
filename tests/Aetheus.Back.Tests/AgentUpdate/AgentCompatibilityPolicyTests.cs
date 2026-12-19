// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.AgentUpdate;
using Aetheus.Back.Components.Servers;
using Aetheus.Shared.Components.Pipelines;

namespace Aetheus.Back.Tests;

public class AgentCompatibilityPolicyTests
{
    private readonly AgentCompatibilityPolicy _sut = new(new TestReleaseCatalog());

    [Fact]
    public void Evaluate_NoHeartbeat_IsUnknown()
    {
        var result = _sut.Evaluate(new ServerDto());

        Assert.Equal(AgentCompatibilityStatus.Unknown, result.Status);
        Assert.Equal(AgentCompatibilityReason.NoHeartbeat, result.Reason);
    }

    [Fact]
    public void Evaluate_CurrentContractAndCapabilities_IsUpToDate()
    {
        var result = _sut.Evaluate(CurrentServer());

        Assert.Equal(AgentCompatibilityStatus.UpToDate, result.Status);
        Assert.Empty(result.MissingCapabilities);
    }

    [Fact]
    public void Evaluate_SupportedOlderSemVer_IsRecommended()
    {
        var server = CurrentServer() with { AgentVersion = "0.9.0" };

        var result = _sut.Evaluate(server);

        Assert.Equal(AgentCompatibilityStatus.UpdateRecommended, result.Status);
        Assert.Equal(AgentCompatibilityReason.OlderSoftware, result.Reason);
    }

    /// <summary>Verifies numeric version-component ordering and prerelease precedence, including
    /// 1.3.0 after 1.2.2553 and nightly builds below their releases.</summary>
    [Theory]
    [InlineData("1.2.2553", "1.3.0", AgentCompatibilityStatus.UpdateRecommended)]
    [InlineData("1.3.0", "1.3.1", AgentCompatibilityStatus.UpdateRecommended)]
    [InlineData("1.3.0-nightly", "1.3.0", AgentCompatibilityStatus.UpdateRecommended)]
    [InlineData("1.3.1", "1.3.0", AgentCompatibilityStatus.UpToDate)]
    // A new series restarts its number at 0: 1.4.0 is above 1.3.16, and not below the 1.4.x agents.
    [InlineData("1.3.16", "1.4.0", AgentCompatibilityStatus.UpdateRecommended)]
    [InlineData("1.4.0", "1.3.16", AgentCompatibilityStatus.UpToDate)]
    [InlineData("1.4.1", "1.4.0", AgentCompatibilityStatus.UpToDate)]
    public void Evaluate_ReleaseNumberVersions_CompareNumerically(string installed, string released, AgentCompatibilityStatus expected)
    {
        var policy = new AgentCompatibilityPolicy(new TestReleaseCatalog(released));

        var result = policy.Evaluate(CurrentServer() with { AgentVersion = installed });

        Assert.Equal(expected, result.Status);
    }

    [Fact]
    public void Evaluate_NoPublishedRelease_ShowsUpdatesUnavailable_NotUpToDate()
    {
        // Before the first aetheus-agent release is adopted the catalog holds a 0.0.0 placeholder:
        // every agent is "above" it, which used to read as up to date (review point 3).
        var policy = new AgentCompatibilityPolicy(new TestReleaseCatalog("0.0.0", available: false));

        var result = policy.Evaluate(CurrentServer());

        Assert.Equal(AgentCompatibilityStatus.UpdatesUnavailable, result.Status);
        Assert.Equal(AgentCompatibilityReason.NoAgentReleasePublished, result.Reason);
        Assert.Equal(string.Empty, result.TargetVersion);
    }

    [Fact]
    public void Evaluate_NoPublishedRelease_StillReportsAnUnsupportedProtocolAsRequired()
    {
        var policy = new AgentCompatibilityPolicy(new TestReleaseCatalog("0.0.0", available: false));

        var result = policy.Evaluate(CurrentServer() with { AgentProtocolVersion = 0 });

        Assert.Equal(AgentCompatibilityStatus.UpdateRequired, result.Status);
    }

    [Fact]
    public void Evaluate_UnsupportedProtocol_IsRequired()
    {
        var server = CurrentServer() with { AgentProtocolVersion = 0 };

        var result = _sut.Evaluate(server);

        Assert.Equal(AgentCompatibilityStatus.UpdateRequired, result.Status);
        Assert.Equal(AgentCompatibilityReason.UnsupportedProtocol, result.Reason);
    }

    [Fact]
    public void Evaluate_PreviousProtocol_IsRequired()
    {
        var server = CurrentServer() with { AgentProtocolVersion = AgentProtocol.CurrentVersion - 1 };

        var result = _sut.Evaluate(server);

        Assert.Equal(AgentCompatibilityStatus.UpdateRequired, result.Status);
        Assert.Equal(AgentCompatibilityReason.UnsupportedProtocol, result.Reason);
    }

    [Fact]
    public void Evaluate_MissingRequiredCapability_IsRequired()
    {
        var server = CurrentServer() with
        {
            PipelineRunnerEnabled = true,
            AgentCapabilities = [AgentCapabilities.SelfUpdate]
        };

        var result = _sut.Evaluate(server);

        Assert.Equal(AgentCompatibilityStatus.UpdateRequired, result.Status);
        Assert.Contains(AgentCapabilities.PipelineBuild, result.MissingCapabilities);
    }

    [Fact]
    public void CurrentProtocolFixture_DeserializesAdditively()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "agent-protocol", "v2-heartbeat.json");
        var heartbeat = JsonSerializer.Deserialize<ServerHeartbeatDto>(
            File.ReadAllText(path),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(heartbeat);
        Assert.Equal(AgentProtocol.CurrentVersion, heartbeat.AgentProtocolVersion);
        Assert.Contains(AgentCapabilities.SelfUpdate, heartbeat.AgentCapabilities!);
    }

    [Fact]
    public void AgentUpdateWaitingResponse_DeserializesWithFrozenNMinusOneNonNullableTaskId()
    {
        var path = Path.Combine(
            AppContext.BaseDirectory,
            "fixtures",
            "agent-protocol",
            "agent-update-waiting-v2.json");

        var response = JsonSerializer.Deserialize<NMinusOneAgentUpdateResponse>(
            File.ReadAllText(path),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(response);
        Assert.Equal(42, response.RequestId);
        Assert.Equal(0, response.TaskId);
        Assert.Equal("WaitingForIdle", response.Status);
    }

    [Fact]
    public void CanExecute_AnOnlineAgentOnTheCurrentProtocolWithTheCapability_CanRunIt() =>
        Assert.True(_sut.CanExecute(CurrentServer(), AgentCapabilities.SelfUpdate));

    [Fact]
    public void CanExecute_AnOfflineAgent_CannotRunAnything() =>
        Assert.False(_sut.CanExecute(CurrentServer() with { Status = ServerStatus.Offline }, AgentCapabilities.SelfUpdate));

    [Fact]
    public void CanExecute_AnAgentThatNeverReportedItsProtocol_CannotRunAnything() =>
        Assert.False(_sut.CanExecute(CurrentServer() with { AgentProtocolVersion = null }, AgentCapabilities.SelfUpdate));

    [Fact]
    public void CanExecute_AnAgentOnAnUnsupportedProtocol_CannotRunAnything() =>
        Assert.False(_sut.CanExecute(CurrentServer() with { AgentProtocolVersion = 0 }, AgentCapabilities.SelfUpdate));

    [Fact]
    public void CanExecute_AnAgentWithoutTheCapability_CannotRunIt() =>
        Assert.False(_sut.CanExecute(CurrentServer(), AgentCapabilities.Deployment));

    // ---------- R-20: unsigned releases are offered and marked ----------

    private static AgentReleaseArchiveDto LinuxArchive(bool signed) => new()
    {
        Platform = "linux",
        Architecture = "x64",
        FileName = "aetheus-agent-linux-x64-v1.1.0.tar.gz",
        SizeBytes = 1,
        Sha256 = new string('a', 64),
        Signature = signed ? new AgentReleaseSignatureDto { Algorithm = "ecdsa-p256-sha256", KeyId = new string('b', 32), Value = "v" } : null
    };

    [Fact]
    public void Evaluate_AnUnsignedReleaseOffered_IsStillRecommended_AndMarkedUnsigned()
    {
        var policy = new AgentCompatibilityPolicy(new TestReleaseCatalog("1.1.0", archives: [LinuxArchive(signed: false)]));

        var result = policy.Evaluate(CurrentServer());

        Assert.Equal(AgentCompatibilityStatus.UpdateRecommended, result.Status);
        Assert.True(result.TargetReleaseUnsigned);
        Assert.False(result.InstalledReleaseUnsigned);
    }

    [Fact]
    public void Evaluate_AnAgentAtTheVersionOfTheUnsignedRelease_IsMarkedUnsigned()
    {
        var policy = new AgentCompatibilityPolicy(new TestReleaseCatalog("1.1.0", archives: [LinuxArchive(signed: false)]));

        var result = policy.Evaluate(CurrentServer() with { AgentVersion = "1.1.0" });

        Assert.True(result.InstalledReleaseUnsigned);
    }

    [Fact]
    public void Evaluate_AServerRecordedAsInstalledUnsigned_IsMarked_EvenWhenTheReleaseOfferedIsSigned()
    {
        var policy = new AgentCompatibilityPolicy(new TestReleaseCatalog("1.1.0", archives: [LinuxArchive(signed: true)]));

        var result = policy.Evaluate(CurrentServer() with { AgentReleaseUnsigned = true });

        Assert.False(result.TargetReleaseUnsigned);
        Assert.True(result.InstalledReleaseUnsigned);
    }

    [Fact]
    public void Evaluate_ASignedRelease_MarksNothing()
    {
        var policy = new AgentCompatibilityPolicy(new TestReleaseCatalog("1.0.0", archives: [LinuxArchive(signed: true)]));

        var result = policy.Evaluate(CurrentServer());

        Assert.False(result.TargetReleaseUnsigned);
        Assert.False(result.InstalledReleaseUnsigned);
    }

    // ADR-062, amendment of 2026-12-16 (incident: agent 1.7.23 built with another scanner manifest than backend 1.7.39).
    private static readonly string OtherScannerManifest = new('e', 64);

    // On the adopted manifest a scanner manifest signature is a verified one (the catalog refuses any other).
    private static readonly AgentReleaseSignatureDto VerifiedSignature =
        new() { Algorithm = "ecdsa-p256-sha256", KeyId = new string('b', 32), Value = "v" };

    private static ServerDto Runner(string version = "1.0.0") =>
        CurrentServer() with
        {
            AgentVersion = version,
            PipelineRunnerEnabled = true,
            AgentCapabilities = [AgentCapabilities.SelfUpdate, AgentCapabilities.PipelineBuild]
        };

    [Theory]
    [InlineData(false, "1.0.0")]
    [InlineData(true, "1.0.0")]
    [InlineData(true, "1.1.0")]
    [InlineData(false, "1.1.0")]
    public void Evaluate_AReleaseBuiltWithAnotherScannerManifest_IsNeverRecommendedNorUpToDate(bool runner, string installed)
    {
        var policy = new AgentCompatibilityPolicy(new TestReleaseCatalog(
            "1.1.0", archives: [LinuxArchive(signed: true)],
            scannerManifestSha256: OtherScannerManifest, scannerManifestSignature: VerifiedSignature));
        var server = runner ? Runner(installed) : CurrentServer() with { AgentVersion = installed };

        var result = policy.Evaluate(server);

        Assert.Equal(AgentCompatibilityStatus.ScannerManifestIncompatible, result.Status);
        Assert.Equal(AgentCompatibilityReason.ScannerManifestDiffers, result.Reason);
        Assert.Equal(OtherScannerManifest, result.TargetScannerManifestSha256);
        Assert.Equal(ScannerManifestCatalog.Sha256, result.BackendScannerManifestSha256);
    }

    [Fact]
    public void Evaluate_AReleaseBuiltWithThisBackendsScannerManifest_IsRecommendedToARunner()
    {
        var policy = new AgentCompatibilityPolicy(new TestReleaseCatalog(
            "1.1.0", archives: [LinuxArchive(signed: true)],
            scannerManifestSha256: ScannerManifestCatalog.Sha256, scannerManifestSignature: VerifiedSignature));

        var result = policy.Evaluate(Runner());

        Assert.Equal(AgentCompatibilityStatus.UpdateRecommended, result.Status);
        Assert.Equal(ScannerManifestCatalog.Sha256, result.TargetScannerManifestSha256);
    }

    [Fact]
    public void Evaluate_AnAgentNewerThanTheRelease_KeepsItsState_WhateverTheReleasesScannerManifest()
    {
        var policy = new AgentCompatibilityPolicy(new TestReleaseCatalog(
            "1.1.0", archives: [LinuxArchive(signed: true)],
            scannerManifestSha256: OtherScannerManifest, scannerManifestSignature: VerifiedSignature));

        Assert.Equal(AgentCompatibilityStatus.UpToDate, policy.Evaluate(Runner("1.2.0")).Status);
    }

    /// <summary>A release from before the amendment attests no scanner manifest: never recommended to a runner.</summary>
    [Fact]
    public void Evaluate_AReleaseWithoutScannerManifest_IsUnknownForARunner_AndStillRecommendedElsewhere()
    {
        var policy = new AgentCompatibilityPolicy(new TestReleaseCatalog("1.1.0", archives: [LinuxArchive(signed: true)]));

        var runner = policy.Evaluate(Runner());
        var other = policy.Evaluate(CurrentServer());

        Assert.Equal(AgentCompatibilityStatus.ScannerManifestIncompatible, runner.Status);
        Assert.Equal(AgentCompatibilityReason.ScannerManifestUnknown, runner.Reason);
        Assert.Null(runner.TargetScannerManifestSha256);
        Assert.Equal(AgentCompatibilityStatus.UpdateRecommended, other.Status);
    }

    /// <summary>A signed release whose digest carries no signature (stripped, or a pre-amendment signer): not attested.</summary>
    [Fact]
    public void Evaluate_ADigestWithoutSignature_OnASignedRelease_IsNotTrusted()
    {
        var policy = new AgentCompatibilityPolicy(new TestReleaseCatalog(
            "1.1.0", archives: [LinuxArchive(signed: true)], scannerManifestSha256: ScannerManifestCatalog.Sha256));

        var result = policy.Evaluate(Runner());

        Assert.Equal(AgentCompatibilityStatus.ScannerManifestIncompatible, result.Status);
        Assert.Equal(AgentCompatibilityReason.ScannerManifestUnknown, result.Reason);
        Assert.Equal(ScannerManifestCatalog.Sha256, result.TargetScannerManifestSha256);
    }

    /// <summary>Refusing needs no trust: a signed release that declares another digest without signing it (the first
    /// release after the amendment, signed by runners on 1.7.24 whose signer keeps the field but does not sign it) is
    /// incompatible for every agent older than it, runner or not, never "unknown", and the state names the declared
    /// digest.</summary>
    [Theory]
    [InlineData(true, "1.0.0")]
    [InlineData(false, "1.0.0")]
    [InlineData(true, "1.1.0")]
    public void Evaluate_ADeclaredButUnsignedDigestThatDiffers_OnASignedRelease_IsIncompatible(bool runner, string installed)
    {
        var policy = new AgentCompatibilityPolicy(new TestReleaseCatalog(
            "1.1.0", archives: [LinuxArchive(signed: true)], scannerManifestSha256: OtherScannerManifest));
        var server = runner ? Runner(installed) : CurrentServer() with { AgentVersion = installed };

        var result = policy.Evaluate(server);

        Assert.Equal(AgentCompatibilityStatus.ScannerManifestIncompatible, result.Status);
        Assert.Equal(AgentCompatibilityReason.ScannerManifestDiffers, result.Reason);
        Assert.Equal(OtherScannerManifest, result.TargetScannerManifestSha256);
    }

    /// <summary>R-20: on a wholly unsigned release the digest is as trustworthy as the rest, so it decides.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Evaluate_ADigestOnAWhollyUnsignedRelease_Decides(bool matches)
    {
        var policy = new AgentCompatibilityPolicy(new TestReleaseCatalog(
            "1.1.0", archives: [LinuxArchive(signed: false)],
            scannerManifestSha256: matches ? ScannerManifestCatalog.Sha256 : OtherScannerManifest));

        var result = policy.Evaluate(Runner());

        Assert.Equal(
            matches ? AgentCompatibilityStatus.UpdateRecommended : AgentCompatibilityStatus.ScannerManifestIncompatible,
            result.Status);
    }

    /// <summary>A runner already at a release that attests nothing: its own heartbeat report decides.</summary>
    [Theory]
    [InlineData(true, AgentCompatibilityStatus.UpToDate)]
    [InlineData(false, AgentCompatibilityStatus.ScannerManifestIncompatible)]
    public void Evaluate_ARunnerAtAnUnattestedRelease_IsJudgedOnTheScannerManifestItReports(bool reportsBackends, AgentCompatibilityStatus expected)
    {
        var policy = new AgentCompatibilityPolicy(new TestReleaseCatalog("1.1.0", archives: [LinuxArchive(signed: true)]));
        var server = Runner("1.1.0") with
        {
            ScannerCapabilities = [$"scanner-manifest:sha256:{(reportsBackends ? ScannerManifestCatalog.Sha256 : OtherScannerManifest)}"]
        };

        Assert.Equal(expected, policy.Evaluate(server).Status);
    }

    private static ServerDto CurrentServer() => new()
    {
        AgentVersion = "1.0.0",
        AgentProtocolVersion = AgentProtocol.CurrentVersion,
        AgentCapabilities = [AgentCapabilities.SelfUpdate],
        LastHeartbeat = new DateTime(2026, 7, 29, 12, 0, 0, DateTimeKind.Utc),
        Status = ServerStatus.Online
    };

    private sealed class TestReleaseCatalog(
        string softwareVersion = "1.0.0", bool available = true, List<AgentReleaseArchiveDto>? archives = null,
        string? scannerManifestSha256 = null, AgentReleaseSignatureDto? scannerManifestSignature = null) : IAgentReleaseCatalog
    {
        public AgentReleaseManifestDto Current { get; } = new()
        {
            ScannerManifestSha256 = scannerManifestSha256,
            ScannerManifestSignature = scannerManifestSignature,
            Archives = archives ?? [],
            SoftwareVersion = softwareVersion,
            ProtocolVersion = AgentProtocol.CurrentVersion,
            MinimumSupportedProtocol = AgentProtocol.MinimumSupportedVersion,
            MaximumSupportedProtocol = AgentProtocol.MaximumSupportedVersion,
            SoftwareCapabilities = [.. AgentCapabilities.SoftwareCapabilities],
            Commit = "test"
        };

        public bool IsAvailable => available;

        public string? FindArchivePath(string fileName) => null;
    }

    private sealed record NMinusOneAgentUpdateResponse
    {
        public int RequestId { get; init; }
        public int TaskId { get; init; }
        public string Status { get; init; } = string.Empty;
        public string TargetVersion { get; init; } = string.Empty;
        public int BlockingTaskCount { get; init; }
        public bool Created { get; init; }
    }
}
