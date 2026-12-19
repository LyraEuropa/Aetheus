// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Aetheus.Agent.Core.Configuration;
using Aetheus.Agent.Core.Executors;
using Aetheus.Agent.Core.Functions;
using Aetheus.Agent.Core.Operations;
using Aetheus.Agent.Core.Services;
using Aetheus.Back.Components.AgentUpdate;
using Aetheus.Shared.Components.Pipelines;
using Aetheus.Shared.Components.Servers;
using Aetheus.Tests.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using static Aetheus.Back.Tests.AgentReleaseTestKit;

namespace Aetheus.Back.Tests;

/// <summary>
/// ADR-063, the whole chain with nothing replaced but the network: the real <c>sign-agent-release</c> function signs a
/// release directory with a key it reads from a run variable, the real backend catalog adopts (or refuses) what the
/// store then holds, and the real agent self-update installs (or refuses) what the catalog serves. The only throwaway
/// is the key pair, which the build under test trusts through its trusted keys set.
/// </summary>
public sealed class AgentReleaseSigningChainTests : IDisposable
{
    private static readonly string S = $"{AgentReleaseCatalog.AgentSeries().Major}.{AgentReleaseCatalog.AgentSeries().Minor}";
    private static readonly string Version = $"{S}.1";
    private static readonly string FileName = $"aetheus-agent-windows-x64-v{Version}.zip";
    private const string Release = ".pipeline-artifacts/agent-release";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Directory.CreateTempSubdirectory("agent-signing-chain-").FullName;
    private readonly AgentReleaseTestKey _key = new();
    private readonly CapturingLogger _logger = new();
    private readonly FakeAgentReleaseStore _store = new();
    private readonly List<AgentReleaseCatalog> _catalogs = [];
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 16, 8, 0, 0, TimeSpan.Zero));
    private readonly IServerApiClient _api = Substitute.For<IServerApiClient>();
    private readonly byte[] _archive = Zip(("Aetheus.Agent.Windows.exe", "pipeline build"u8.ToArray()), ("dependency.dll", "dependency"u8.ToArray()));

    public void Dispose()
    {
        foreach (var catalog in _catalogs)
            catalog.Dispose();
        _key.Dispose();
        TestDirectories.Delete(_root);
    }

    private string Workspace => Path.Combine(_root, "ws");

    private string ReleaseDirectory => Path.Combine(Workspace, Release);

    private string CatalogCache => Path.Combine(_root, "cache");

    /// <summary>What the Verify release stage leaves: the archive and an unsigned manifest that declares it.</summary>
    private void LayOutUnsignedRelease()
    {
        Directory.CreateDirectory(ReleaseDirectory);
        File.WriteAllBytes(Path.Combine(ReleaseDirectory, FileName), _archive);
        var unsigned = Release(Version, Archive(FileName, _archive), unsigned: true);
        var archive = unsigned.Archives[0].Dto with { Platform = "windows" };
        // What generate-agent-release-manifest.sh writes since ADR-062's amendment of 2026-12-16: the scanner manifest the
        // agent embeds, here this build's, so the release matches the backend under test.
        var manifest = unsigned.Manifest with { Archives = [archive], ScannerManifestSha256 = ScannerManifestCatalog.Sha256 };
        File.WriteAllText(
            Path.Combine(ReleaseDirectory, "agent-release-manifest.json"),
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var keys = Path.Combine(Workspace, SignAgentReleaseFunction.DefaultTrustedKeys);
        Directory.CreateDirectory(Path.GetDirectoryName(keys)!);
        File.WriteAllText(keys, _key.TrustedKeysJson);
    }

    /// <summary>Runs the real function as the pipeline's "Sign the agent archives" step does, with the vault key in the
    /// run variables, and returns its failure (null when it signed).</summary>
    private async Task<string?> SignAsync(AgentReleaseTestKey signingKey)
    {
        var environment = new Dictionary<string, string>
        {
            [PipelineFunctionRequest.WorkspaceVariable] = Workspace,
            [PipelineFunctionVariables.ParametersJson] = JsonSerializer.Serialize(new Dictionary<string, string> { ["directory"] = Release }),
            [SignAgentReleaseFunction.DefaultKeyVariable] = signingKey.PrivateKeyBase64
        };
        var result = await new PipelineFunctionOperationExecutor([new SignAgentReleaseFunction()]).ExecuteAsync(
            OperationKind.PipelineFunction, "sign-agent-release", environment, 30, (_, _) => Task.CompletedTask, Ct);
        return result.ExitCode == 0 ? null : result.FailureReason;
    }

    private AgentReleaseManifestDto SignedManifest() => JsonSerializer.Deserialize<AgentReleaseManifestDto>(
        File.ReadAllText(Path.Combine(ReleaseDirectory, "agent-release-manifest.json")), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    /// <summary>The artifact the pipeline publishes: the manifest and the archive the release directory holds.</summary>
    private void Publish(int artifactId, AgentReleaseManifestDto manifest, byte[] bytes) =>
        _store.Add(artifactId, Commit, (manifest, [(manifest.Archives[0], bytes)]));

    private async Task<AgentReleaseCatalog> AdoptAsync()
    {
        var catalog = AgentReleaseTestKit.CreateCatalog(CatalogCache, RunningLock(), _time, _logger, trust: _key.Trust);
        _catalogs.Add(catalog);
        await catalog.RefreshAsync(_store, Ct);
        return catalog;
    }

    private AgentSelfUpdateOperationExecutor AgentServing(AgentReleaseManifestDto manifest, byte[] served)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new CatalogBackend(manifest, served)));
        var work = Directory.CreateDirectory(Path.Combine(_root, "agent-work")).FullName;
        return new AgentSelfUpdateOperationExecutor(
            factory,
            Options.Create(new AetheusAgentOptions { WorkDirectory = work, ServerUrl = "https://backend.test" }),
            _api, new AgentState { ServerId = 7 }, NullLogger<AgentSelfUpdateOperationExecutor>.Instance)
        {
            TrustOverride = _key.Trust,
            RunningVersionOverride = "1.0.0",
            IsWindowsOverride = true,
            InstallDirectoryOverride = Directory.CreateDirectory(Path.Combine(_root, "install")).FullName,
            DetachedLaunchOverride = (_, _) => { }
        };
    }

    private async Task<(ExecutorResult Result, List<string> Output)> UpdateAsync(AgentSelfUpdateOperationExecutor agent)
    {
        var output = new List<string>();
        var result = await agent.ExecuteAsync(
            OperationKind.AgentSelfUpdate, "", new Dictionary<string, string> { ["AETHEUS_AGENT_TARGET_VERSION"] = Version }, 60,
            (line, _) => { output.Add(line); return Task.CompletedTask; }, Ct);
        return (result, output);
    }

    [Fact]
    public async Task ASignedRelease_FlowsFromThePipelineStep_ThroughTheCatalog_ToAnInstalledAgent()
    {
        LayOutUnsignedRelease();
        Assert.Null(await SignAsync(_key));
        Publish(1, SignedManifest(), _archive);

        var catalog = await AdoptAsync();
        var (result, output) = await UpdateAsync(
            AgentServing(catalog.Current, File.ReadAllBytes(catalog.FindArchivePath(FileName)!)));

        Assert.Equal(Version, catalog.Current.SoftwareVersion);
        Assert.Equal(_key.KeyId, Assert.Single(catalog.Current.Archives).Signature!.KeyId);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains($"Release signature verified (key {_key.KeyId}).", output);
        await _api.Received().ReportUpdateProgressAsync(
            7, Arg.Is<AgentUpdateProgressReport>(report => report.Phase == AgentUpdatePhase.LaunchingUpdater), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnArchiveSwappedInTheStoreAfterSigning_IsRefusedByTheCatalog_AndByAnAgentServedItDirectly()
    {
        LayOutUnsignedRelease();
        Assert.Null(await SignAsync(_key));
        var signed = SignedManifest();
        var swapped = Zip(("Aetheus.Agent.Windows.exe", "attacker build"u8.ToArray()));
        // Archive and SHA-256 replaced together and the manifest rewritten to match: what a compromised store can do.
        var forgedEntry = signed.Archives[0] with
        {
            SizeBytes = swapped.LongLength,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(swapped))
        };
        var forged = signed with { Archives = [forgedEntry] };
        Publish(1, forged, swapped);

        var catalog = await AdoptAsync();
        Assert.False(catalog.IsAvailable);
        Assert.Equal(1, _logger.Count(LogLevel.Warning, "artifact 1 is refused"));

        // The catalog refused it, so the agent is served the forged release straight, as a hostile server could.
        var (result, output) = await UpdateAsync(AgentServing(forged, swapped));
        Assert.Equal(-1, result.ExitCode);
        Assert.Contains(output, line => line.Contains("the signature does not match the archive", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AKeyTheTrustedSetDoesNotList_IsRefusedByTheSigner_AndAReleasePublishedUnsignedAnyway_IsOnlyMarked()
    {
        LayOutUnsignedRelease();
        using var stranger = new AgentReleaseTestKey();

        var failure = await SignAsync(stranger);

        // The signer fails the run, so the pipeline publishes nothing; the manifest is left unsigned, never half-signed.
        Assert.Contains("is not listed in", failure, StringComparison.Ordinal);
        var manifest = SignedManifest();
        Assert.Null(manifest.Archives[0].Signature);
        // R-20 (ADR-063 as amended): an unsigned release that is published anyway is adopted, marked unsigned.
        Publish(1, manifest, _archive);
        var catalog = await AdoptAsync();
        Assert.True(catalog.IsAvailable);
        Assert.True(AgentReleaseSignatureState.IsUnsigned(catalog.Current));
        Assert.Equal(0, _logger.Count(LogLevel.Warning, "artifact 1 is refused"));
        Assert.Equal(1, _logger.Count(LogLevel.Warning, "is NOT SIGNED"));
    }

    /// <summary>ADR-062, amendment of 2026-12-16: the signer attests the scanner manifest digest, the catalog verifies it and
    /// the policy relies on it.</summary>
    [Fact]
    public async Task TheScannerManifestDigest_IsSignedByThePipelineStep_AndVerifiedByTheCatalog()
    {
        LayOutUnsignedRelease();
        Assert.Null(await SignAsync(_key));
        Publish(1, SignedManifest(), _archive);

        var catalog = await AdoptAsync();

        Assert.True(catalog.IsAvailable);
        Assert.Equal(_key.KeyId, catalog.Current.ScannerManifestSignature!.KeyId);
        Assert.Equal(AgentReleaseScannerManifestMatch.Matches, AgentReleaseScannerManifest.Compare(catalog.Current));
    }

    /// <summary>A digest rewritten after signing (to pass a release off as built with this backend's scanner manifest, or
    /// to block updates) breaks the signature: the catalog refuses the release, it is never offered.</summary>
    [Fact]
    public async Task AScannerManifestDigestChangedAfterSigning_IsRefusedByTheCatalog()
    {
        LayOutUnsignedRelease();
        Assert.Null(await SignAsync(_key));
        var forged = SignedManifest() with { ScannerManifestSha256 = new string('e', 64) };
        Publish(1, forged, _archive);

        var catalog = await AdoptAsync();

        Assert.False(catalog.IsAvailable);
        Assert.Equal(1, _logger.Count(LogLevel.Warning, "artifact 1 is refused"));
    }

    /// <summary>A digest whose signature was removed while the archives stay signed is adopted (the archives are
    /// authentic) but not trusted: its scanner manifest is unknown, so no runner is offered it.</summary>
    [Fact]
    public async Task AScannerManifestSignatureStripped_LeavesTheReleaseAdopted_ButItsScannerManifestUnknown()
    {
        LayOutUnsignedRelease();
        Assert.Null(await SignAsync(_key));
        Publish(1, SignedManifest() with { ScannerManifestSignature = null }, _archive);

        var catalog = await AdoptAsync();

        Assert.True(catalog.IsAvailable);
        Assert.Equal(AgentReleaseScannerManifestMatch.Unknown, AgentReleaseScannerManifest.Compare(catalog.Current));
        // The transition exception is normal operation (production adopts its pre-amendment release at every backend
        // start): logged at Information, never a warning line.
        Assert.Equal(1, _logger.Count(LogLevel.Information, "attests no scanner manifest"));
        Assert.Equal(0, _logger.Count(LogLevel.Warning, "scanner manifest"));
    }

    /// <summary>What a runner on agent 1.7.24 produces for the first release after the amendment: its sign-agent-release
    /// signs the archives and keeps the declared digest without signing it. A declared digest that is not this backend's
    /// is refused all the same (refusing needs no trust): adopted, never installable, and logged as a warning naming it.</summary>
    [Fact]
    public async Task APreAmendmentSignerKeepingAnotherDeclaredDigest_LeavesTheReleaseAdopted_ButRefused()
    {
        LayOutUnsignedRelease();
        Assert.Null(await SignAsync(_key));
        var other = new string('e', 64);
        Publish(1, SignedManifest() with { ScannerManifestSha256 = other, ScannerManifestSignature = null }, _archive);

        var catalog = await AdoptAsync();

        Assert.True(catalog.IsAvailable);
        Assert.Equal(AgentReleaseScannerManifestMatch.Differs, AgentReleaseScannerManifest.Compare(catalog.Current));
        Assert.Contains(other, AgentReleaseScannerManifest.UpdateRefusal(catalog.Current), StringComparison.Ordinal);
        Assert.Equal(1, _logger.Count(LogLevel.Warning, $"declares scanner manifest {other}"));
    }

    /// <summary>The backend as the agent sees it: the manifest the catalog serves and the archive bytes it holds.</summary>
    private sealed class CatalogBackend(AgentReleaseManifestDto manifest, byte[] archive) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/agent-release-manifest.json", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(manifest) });
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) };
            response.Content.Headers.ContentLength = archive.LongLength;
            response.Headers.TryAddWithoutValidation("X-Content-SHA256", Convert.ToHexString(SHA256.HashData(archive)));
            return Task.FromResult(response);
        }
    }
}
