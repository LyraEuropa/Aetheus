// SPDX-License-Identifier: EUPL-1.2
using System.Text;
using Aetheus.Back.Components.AgentUpdate;
using Aetheus.Back.Services;
using Aetheus.Tests.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using static Aetheus.Back.Tests.AgentReleaseTestKit;

namespace Aetheus.Back.Tests;

/// <summary>
/// ADR-063: the catalog adopts a published agent release whose archives carry a signature only when it is the
/// signature of a trusted key, made over this release (version, commit, file name) and the bytes it stores; since R-20
/// a release with no signature at all is adopted on its sizes and SHA-256, marked unsigned. Each test publishes the honest,
/// signed release 1 and a defective release 2 that departs from it in one thing; the defective one is refused (once,
/// logged) and release 1 stays the adopted one.
/// </summary>
public sealed class AgentReleaseCatalogSignatureTests : IDisposable
{
    private static readonly string S = $"{AgentReleaseCatalog.AgentSeries().Major}.{AgentReleaseCatalog.AgentSeries().Minor}";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly CapturingLogger _logger = new();
    private readonly string _cache = Path.Combine(Path.GetTempPath(), $"aetheus-release-signature-{Guid.NewGuid():N}");
    private readonly FakeAgentReleaseStore _store = new();
    private readonly List<AgentReleaseCatalog> _catalogs = [];
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 16, 8, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        foreach (var catalog in _catalogs)
            catalog.Dispose();
        if (Directory.Exists(_cache))
            Directory.Delete(_cache, recursive: true);
    }

    private AgentReleaseCatalog CreateCatalog(AgentReleaseTrust? trust = null)
    {
        var catalog = AgentReleaseTestKit.CreateCatalog(_cache, RunningLock(), _time, _logger, trust: trust);
        _catalogs.Add(catalog);
        return catalog;
    }

    private async Task AssertRefusedAsync(AgentReleaseCatalog catalog, string reasonFragment)
    {
        await catalog.RefreshAsync(_store, Ct);

        Assert.Equal($"{S}.1", catalog.Current.SoftwareVersion);
        Assert.Equal(1, _logger.Count(LogLevel.Warning, "artifact 2 is refused"));
        Assert.Equal(1, _logger.Count(LogLevel.Warning, reasonFragment));
        Assert.Null(catalog.FindArchivePath($"aetheus-agent-linux-x64-v{S}.2.tar.gz"));
    }

    private void AddHonestReleaseOne() => _store.Add(1, Commit, Release($"{S}.1", LinuxArchive($"{S}.1")));

    [Fact]
    public async Task ASignedRelease_IsAdopted_AndItsSignatureIsServedInTheManifest()
    {
        AddHonestReleaseOne();
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, Ct);

        Assert.Equal($"{S}.1", catalog.Current.SoftwareVersion);
        var signature = Assert.Single(catalog.Current.Archives).Signature;
        Assert.NotNull(signature);
        Assert.Equal(SigningKey.KeyId, signature.KeyId);
    }

    [Fact]
    public async Task AnUnsignedRelease_IsAdopted_MarkedAndLoggedAsNotSigned()
    {
        // R-20 (ADR-063 as amended): absence of signature is marked, not refused.
        AddHonestReleaseOne();
        _store.Add(2, Commit, Release($"{S}.2", LinuxArchive($"{S}.2"), unsigned: true));
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, Ct);

        Assert.Equal($"{S}.2", catalog.Current.SoftwareVersion);
        Assert.True(AgentReleaseSignatureState.IsUnsigned(catalog.Current));
        Assert.NotNull(catalog.FindArchivePath($"aetheus-agent-linux-x64-v{S}.2.tar.gz"));
        Assert.Equal(1, _logger.Count(LogLevel.Warning, "is NOT SIGNED"));
        Assert.Equal(0, _logger.Count(LogLevel.Warning, "is refused"));
    }

    [Fact]
    public async Task AnUnsignedRelease_IsAdopted_EvenByABackThatTrustsNoKey()
    {
        _store.Add(2, Commit, Release($"{S}.2", LinuxArchive($"{S}.2"), unsigned: true));
        var catalog = CreateCatalog(new AgentReleaseTrust([]));

        await catalog.RefreshAsync(_store, Ct);

        Assert.True(catalog.IsAvailable);
        Assert.Equal($"{S}.2", catalog.Current.SoftwareVersion);
    }

    [Fact]
    public async Task AnUnsignedReleaseWhoseArchiveIsNotTheDeclaredBytes_IsStillRefused()
    {
        // Unsigned is accepted on the declared size and SHA-256 alone, so those are still checked on the stored bytes.
        var unsigned = Release($"{S}.2", LinuxArchive($"{S}.2"), unsigned: true);
        var declared = unsigned.Archives[0].Dto;
        var swapped = Encoding.UTF8.GetBytes("an archive the pipeline never built");
        AddHonestReleaseOne();
        _store.Add(2, Commit, (unsigned.Manifest, [(declared, swapped)]));

        await AssertRefusedAsync(CreateCatalog(), "mismatch");
    }

    [Fact]
    public async Task ASignedRelease_IsNotMarkedUnsigned()
    {
        AddHonestReleaseOne();
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, Ct);

        Assert.False(AgentReleaseSignatureState.IsUnsigned(catalog.Current));
        Assert.Equal(0, _logger.Count(LogLevel.Warning, "is NOT SIGNED"));
    }

    [Fact]
    public async Task ASignatureOfAKeyThisBuildDoesNotTrust_IsRefused()
    {
        using var attacker = new AgentReleaseTestKey();
        AddHonestReleaseOne();
        _store.Add(2, Commit, Release($"{S}.2", LinuxArchive($"{S}.2"), signer: attacker));

        await AssertRefusedAsync(CreateCatalog(), $"the signing key {attacker.KeyId} is not trusted by this build");
    }

    [Fact]
    public async Task AnArchiveSwappedAfterSigning_IsRefused_EvenWhenTheManifestDeclaresTheSwappedBytes()
    {
        // Archive and SHA-256 replaced together, the manifest rewritten to match: what a compromised store can do.
        var signed = Release($"{S}.2", LinuxArchive($"{S}.2"));
        var swapped = Encoding.UTF8.GetBytes("an archive the pipeline never built");
        var forged = Archive(signed.Archives[0].Dto.FileName, swapped).Dto with { Signature = signed.Archives[0].Dto.Signature };
        AddHonestReleaseOne();
        _store.Add(2, Commit, (signed.Manifest with { Archives = [forged] }, [(forged, swapped)]));

        await AssertRefusedAsync(CreateCatalog(), "the signature does not match the archive");
    }

    [Fact]
    public async Task ADamagedSignature_IsRefused()
    {
        var signed = Release($"{S}.2", LinuxArchive($"{S}.2"));
        var archive = signed.Archives[0];
        var value = archive.Dto.Signature!.Value;
        var damaged = archive.Dto with { Signature = archive.Dto.Signature with { Value = (value[0] == 'A' ? 'B' : 'A') + value[1..] } };
        AddHonestReleaseOne();
        _store.Add(2, Commit, (signed.Manifest with { Archives = [damaged] }, [(damaged, archive.Bytes)]));

        await AssertRefusedAsync(CreateCatalog(), "not signed by a trusted key");
    }

    [Theory]
    [InlineData("keyId")]
    [InlineData("value")]
    [InlineData("algorithm")]
    public async Task ASignatureWithAJsonNullField_IsRefusedAsADefectOfThatRelease_AndTheOlderValidOneIsStillAdopted(string field)
    {
        // "keyId": null reaches the backend as JSON. It must be one refused release, not an exception that aborts the
        // whole refresh at every cycle and leaves the fleet with no adoptable release.
        var signed = Release($"{S}.2", LinuxArchive($"{S}.2"));
        var archive = signed.Archives[0];
        var poisoned = archive.Dto with
        {
            Signature = field switch
            {
                "keyId" => archive.Dto.Signature! with { KeyId = null! },
                "value" => archive.Dto.Signature! with { Value = null! },
                _ => archive.Dto.Signature! with { Algorithm = null! }
            }
        };
        AddHonestReleaseOne();
        _store.Add(2, Commit, (signed.Manifest with { Archives = [poisoned] }, [(poisoned, archive.Bytes)]));

        await AssertRefusedAsync(CreateCatalog(), "field is required");
    }

    [Fact]
    public async Task ASignedArchiveReplayedUnderANewVersion_IsRefused()
    {
        // The archive and signature of release 1, published as release 2: the signature names version 1.
        var old = Release($"{S}.1", LinuxArchive($"{S}.1"));
        var replayed = Release($"{S}.2", LinuxArchive($"{S}.1"));
        AddHonestReleaseOne();
        _store.Add(2, Commit, (replayed.Manifest with { Archives = [old.Archives[0].Dto with { FileName = $"aetheus-agent-linux-x64-v{S}.2.tar.gz" }] },
            [(old.Archives[0].Dto with { FileName = $"aetheus-agent-linux-x64-v{S}.2.tar.gz" }, old.Archives[0].Bytes)]));

        await AssertRefusedAsync(CreateCatalog(), "the signature does not match the archive");
    }

    [Fact]
    public async Task ABackThatTrustsNoKey_AdoptsNothing_EvenForAHonestlySignedRelease()
    {
        AddHonestReleaseOne();
        var catalog = CreateCatalog(new AgentReleaseTrust([]));

        await catalog.RefreshAsync(_store, Ct);

        Assert.False(catalog.IsAvailable);
        Assert.Equal(1, _logger.Count(LogLevel.Warning, "this build embeds no trusted agent release key"));
    }
}
