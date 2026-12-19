// SPDX-License-Identifier: EUPL-1.2
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aetheus.Back.Components.AgentUpdate;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using static Aetheus.Back.Tests.AgentReleaseTestKit;

namespace Aetheus.Back.Tests;

/// <summary>The agent release catalog adopts the releases the independent agent pipeline published
/// (ADR-062): every check the startup validation made on the release baked into the image is now made
/// on each published artifact, which is refused, never offered, when one fails.</summary>
public sealed class AgentReleaseCatalogTests : IDisposable
{
    private const string Commit = AgentReleaseTestKit.Commit;

    // The series this build adopts (AetheusAgentVersionPrefix, embedded as assembly metadata).
    private static readonly string S = $"{AgentReleaseCatalog.AgentSeries().Major}.{AgentReleaseCatalog.AgentSeries().Minor}";
    private static readonly string NextMinor = $"{AgentReleaseCatalog.AgentSeries().Major}.{AgentReleaseCatalog.AgentSeries().Minor + 1}";
    private static readonly string NextMajor = $"{AgentReleaseCatalog.AgentSeries().Major + 1}.{AgentReleaseCatalog.AgentSeries().Minor}";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly CapturingLogger _logger = new();

    private readonly string _cache = Path.Combine(Path.GetTempPath(), $"aetheus-release-catalog-{Guid.NewGuid():N}");
    private readonly FakeAgentReleaseStore _store = new();
    private readonly List<AgentReleaseCatalog> _catalogs = [];
    private readonly IPostgresLeaderLease _lock = RunningLock();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 16, 8, 0, 0, TimeSpan.Zero));

    [Fact]
    public void BeforeAnyPublication_TheReleaseIsUnavailableAndNamesNoVersionAServerCouldBeBehind()
    {
        var catalog = CreateCatalog();

        Assert.False(catalog.IsAvailable);
        Assert.Equal("0.0.0", catalog.Current.SoftwareVersion);
        Assert.Empty(catalog.Current.Archives);
        Assert.Null(catalog.FindArchivePath($"aetheus-agent-linux-x64-v{S}.1.tar.gz"));
    }

    [Fact]
    public async Task APublishedRelease_IsAdoptedAndItsArchiveServedFromTheCache()
    {
        var bytes = Encoding.UTF8.GetBytes("real agent archive");
        _store.Add(1, Commit, Release($"{S}.1", Archive($"aetheus-agent-linux-x64-v{S}.1.tar.gz", bytes)));
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, TestContext.Current.CancellationToken);

        Assert.True(catalog.IsAvailable);
        Assert.Equal($"{S}.1", catalog.Current.SoftwareVersion);
        var path = catalog.FindArchivePath($"aetheus-agent-linux-x64-v{S}.1.tar.gz");
        Assert.NotNull(path);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        Assert.Null(catalog.FindArchivePath($"aetheus-agent-linux-x64-v{S}.0.tar.gz"));
        Assert.Equal([1], _store.Retained);
        // The shared write runs under the lock the expiry cleanup and the quota eviction take.
        await _lock.Received(1).RunSerializedAsync(
            "artifact-retention:1", Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheHighestVersion_IsAdoptedWhateverThePublicationOrder()
    {
        _store.Add(1, Commit, Release($"{S}.12", LinuxArchive($"{S}.12")));
        _store.Add(2, Commit, Release($"{S}.9", LinuxArchive($"{S}.9")));
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, TestContext.Current.CancellationToken);

        Assert.Equal($"{S}.12", catalog.Current.SoftwareVersion);
    }

    [Fact]
    public async Task ALaterHigherRelease_ReplacesTheAdoptedOne_AndALowerOneNever()
    {
        _store.Add(1, Commit, Release($"{S}.3", LinuxArchive($"{S}.3")));
        var catalog = CreateCatalog();
        await catalog.RefreshAsync(_store, TestContext.Current.CancellationToken);

        _store.Add(2, Commit, Release($"{S}.2", LinuxArchive($"{S}.2")));
        await catalog.RefreshAsync(_store, TestContext.Current.CancellationToken);
        Assert.Equal($"{S}.3", catalog.Current.SoftwareVersion);

        _store.Add(3, Commit, Release($"{S}.4", LinuxArchive($"{S}.4")));
        await catalog.RefreshAsync(_store, TestContext.Current.CancellationToken);
        Assert.Equal($"{S}.4", catalog.Current.SoftwareVersion);
        Assert.NotNull(catalog.FindArchivePath($"aetheus-agent-linux-x64-v{S}.4.tar.gz"));
    }

    [Fact]
    public async Task TheUpgradeBridge_ContainingTheBackendProtocol_IsAccepted()
    {
        _store.Add(1, Commit, Release(
            $"{S}.1", LinuxArchive($"{S}.1"),
            minimumSupportedProtocol: AgentProtocol.CurrentVersion - 1,
            maximumSupportedProtocol: AgentProtocol.CurrentVersion));
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, TestContext.Current.CancellationToken);

        Assert.Equal(AgentProtocol.CurrentVersion - 1, catalog.Current.MinimumSupportedProtocol);
    }

    [Fact]
    public async Task AWindowExcludingTheBackendProtocol_IsRefused_AndTheLowerCompatibleOneAdopted()
    {
        _store.Add(1, Commit, Release($"{S}.1", LinuxArchive($"{S}.1")));
        _store.Add(2, Commit, Release(
            $"{S}.2", LinuxArchive($"{S}.2"),
            minimumSupportedProtocol: AgentProtocol.CurrentVersion + 1,
            maximumSupportedProtocol: AgentProtocol.CurrentVersion + 1));
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, TestContext.Current.CancellationToken);

        Assert.Equal($"{S}.1", catalog.Current.SoftwareVersion);
    }

    [Fact]
    public async Task AManifestNamingAnotherCommitThanItsRun_IsRefused()
    {
        _store.Add(1, new string('b', 40), Release($"{S}.1", LinuxArchive($"{S}.1")));
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, TestContext.Current.CancellationToken);

        Assert.False(catalog.IsAvailable);
        Assert.Empty(_store.Retained);
    }

    [Fact]
    public async Task AHashMismatch_IsRefusedForGood_AndNothingIsCached()
    {
        var archive = LinuxArchive($"{S}.1");
        _store.Add(1, Commit, Release($"{S}.1", archive with { Dto = archive.Dto with { Sha256 = new string('0', 64) } }), [archive]);
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, TestContext.Current.CancellationToken);
        await catalog.RefreshAsync(_store, TestContext.Current.CancellationToken);

        Assert.False(catalog.IsAvailable);
        Assert.Equal(1, _store.Extractions(1));
        Assert.False(Directory.Exists(_cache) && Directory.EnumerateFiles(_cache, "*", SearchOption.AllDirectories)
            .Any(file => Path.GetFileName(file) != AgentReleaseCatalog.CacheOwnerFile));
    }

    [Fact]
    public async Task ASizeMismatch_IsRefused()
    {
        var archive = LinuxArchive($"{S}.1");
        _store.Add(1, Commit, Release($"{S}.1", archive with { Dto = archive.Dto with { SizeBytes = archive.Dto.SizeBytes + 1 } }), [archive]);
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, TestContext.Current.CancellationToken);

        Assert.False(catalog.IsAvailable);
    }

    [Fact]
    public async Task AMissingArchive_IsRefused()
    {
        _store.Add(1, Commit, Release($"{S}.1", LinuxArchive($"{S}.1")), []);
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, TestContext.Current.CancellationToken);

        Assert.False(catalog.IsAvailable);
    }

    [Theory]
    [InlineData("../escape.tar.gz", null, null)]
    [InlineData(null, "macos", null)]
    [InlineData(null, null, "riscv")]
    [InlineData(null, "", null)]
    public async Task AnArchiveOutsideTheSupportedShape_IsRefused(string? fileName, string? platform, string? architecture)
    {
        // Signed as built, then the entry altered: an empty platform cannot even be signed, and the shape of what the
        // manifest declares is what this test is about.
        var archive = LinuxArchive($"{S}.1");
        var release = Release($"{S}.1", archive);
        var altered = release.Manifest.Archives[0] with
        {
            FileName = fileName ?? archive.Dto.FileName,
            Platform = platform ?? archive.Dto.Platform,
            Architecture = architecture ?? archive.Dto.Architecture
        };
        _store.Add(1, Commit, (release.Manifest with { Archives = [altered] }, [(altered, archive.Bytes)]), [archive]);
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, TestContext.Current.CancellationToken);

        Assert.False(catalog.IsAvailable);
    }

    [Fact]
    public async Task AnArtifactWithoutManifest_IsRefused()
    {
        _store.AddRaw(1, Commit, Zip(("other.txt", "x"u8.ToArray())));
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, TestContext.Current.CancellationToken);

        Assert.False(catalog.IsAvailable);
    }

    [Fact]
    public async Task TheAdoptedArtifact_IsRetainedAgainOnlyAfterTheRenewalPeriod()
    {
        _store.Add(1, Commit, Release($"{S}.1", LinuxArchive($"{S}.1")));
        var catalog = CreateCatalog();
        await catalog.RefreshAsync(_store, TestContext.Current.CancellationToken);

        _time.Advance(TimeSpan.FromHours(1));
        await catalog.RefreshAsync(_store, TestContext.Current.CancellationToken);
        Assert.Equal([1], _store.Retained);

        _time.Advance(TimeSpan.FromHours(12));
        await catalog.RefreshAsync(_store, TestContext.Current.CancellationToken);
        Assert.Equal([1, 1], _store.Retained);
    }

    // Review point 4: a missing stored file is transient, never a defect of the release.
    [Fact]
    public async Task AMissingStoredFile_IsNotRefused_AndTheReleaseIsAdoptedOnceTheFileIsBack()
    {
        _store.Add(1, Commit, Release($"{S}.1", LinuxArchive($"{S}.1")));
        _store.Hide(1);
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, Ct);
        Assert.False(catalog.IsAvailable);

        _store.Unhide(1);
        await catalog.RefreshAsync(_store, Ct);
        Assert.True(catalog.IsAvailable);
        Assert.Equal($"{S}.1", catalog.Current.SoftwareVersion);
    }

    // Review point 4: two archives under one file name used to throw IOException out of the refresh.
    [Fact]
    public async Task DuplicateArchiveFileNames_RefuseThatRelease_AndTheRefreshGoesOn()
    {
        var x64 = LinuxArchive($"{S}.2");
        var arm64 = x64 with { Dto = x64.Dto with { Architecture = "arm64" } };
        var duplicated = Release($"{S}.2", x64);
        duplicated.Manifest.Archives.Add(arm64.Dto);
        _store.Add(2, Commit, duplicated, [x64]);
        _store.Add(1, Commit, Release($"{S}.1", LinuxArchive($"{S}.1")));
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, Ct);

        Assert.Equal($"{S}.1", catalog.Current.SoftwareVersion);
    }

    // Review point 5: the stored zip must be the bytes the artifact store recorded for the run.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AStoredFileThatNoLongerMatchesItsRecord_IsRefused(bool wrongHash, bool wrongSize)
    {
        _store.Add(2, Commit, Release($"{S}.2", LinuxArchive($"{S}.2")));
        _store.Tamper(2, wrongHash ? new string('0', 64) : null, wrongSize ? 1 : 0);
        _store.Add(1, Commit, Release($"{S}.1", LinuxArchive($"{S}.1")));
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, Ct);

        Assert.Equal($"{S}.1", catalog.Current.SoftwareVersion);
        Assert.Equal(1, _logger.Count(LogLevel.Warning, "artifact 2 is refused"));
    }

    // Review point 6: only the back's own major.minor series is adopted, never a higher one.
    [Fact]
    public async Task AReleaseOfAnotherSeries_IsRefused_AndTheSeriesReleaseAdopted()
    {
        _store.Add(1, Commit, Release($"{S}.1", LinuxArchive($"{S}.1")));
        _store.Add(2, Commit, Release($"{NextMinor}.1", LinuxArchive($"{NextMinor}.1")));
        _store.Add(3, Commit, Release($"{NextMajor}.1", LinuxArchive($"{NextMajor}.1")));
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, Ct);

        Assert.Equal($"{S}.1", catalog.Current.SoftwareVersion);
        Assert.Equal(2, _logger.Count(LogLevel.Warning, $"outside the {S} series"));
    }

    [Fact]
    public async Task OnlyReleasesOfAnotherSeries_LeaveNoReleaseAdoptable()
    {
        _store.Add(1, Commit, Release($"{NextMinor}.1", LinuxArchive($"{NextMinor}.1")));
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, Ct);

        Assert.False(catalog.IsAvailable);
    }

    // Review point 3: the absence of an adoptable release is a warning, said once until it changes.
    [Fact]
    public async Task NoAdoptableRelease_IsLoggedAsAWarningOnce_AndItsReturnOnce()
    {
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, Ct);
        await catalog.RefreshAsync(_store, Ct);
        _store.Add(1, Commit, Release($"{S}.1", LinuxArchive($"{S}.1")));
        await catalog.RefreshAsync(_store, Ct);
        await catalog.RefreshAsync(_store, Ct);

        Assert.Equal(1, _logger.Count(LogLevel.Warning, "No agent release is adoptable"));
        Assert.Equal(1, _logger.Count(LogLevel.Information, "adoptable again"));
    }

    // Review point 7: the inflated manifest is bounded, whatever its header declares.
    [Fact]
    public async Task AManifestLargerThanTheCap_IsRefused_EvenWhenItsHeaderLies()
    {
        var oversized = new string(' ', 1024 * 1024 + 1);
        var zip = Zip(
            (PublishedAgentReleaseArchive.Folder + PublishedAgentReleaseArchive.ManifestName, Encoding.UTF8.GetBytes(oversized)));
        _store.AddRaw(1, Commit, ForgeUncompressedSize(zip, PublishedAgentReleaseArchive.ManifestName, 10));
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, Ct);

        Assert.False(catalog.IsAvailable);
        Assert.Equal(1, _logger.Count(LogLevel.Warning, "artifact 1 is refused"));
    }

    // Review point 7: a failed retention write still drops the previous cache, and the new release is served.
    [Fact]
    public async Task AFailedRetention_StillServesTheNewRelease_AndRemovesThePreviousCache()
    {
        _store.Add(1, Commit, Release($"{S}.1", LinuxArchive($"{S}.1")));
        var catalog = CreateCatalog();
        await catalog.RefreshAsync(_store, Ct);
        var previous = Path.GetDirectoryName(catalog.FindArchivePath($"aetheus-agent-linux-x64-v{S}.1.tar.gz"))!;

        _store.FailRetain = true;
        _store.Add(2, Commit, Release($"{S}.2", LinuxArchive($"{S}.2")));
        await Assert.ThrowsAsync<IOException>(() => catalog.RefreshAsync(_store, Ct));

        Assert.Equal($"{S}.2", catalog.Current.SoftwareVersion);
        Assert.False(Directory.Exists(previous));
    }

    [Fact]
    public async Task Stopping_RemovesTheCache()
    {
        _store.Add(1, Commit, Release($"{S}.1", LinuxArchive($"{S}.1")));
        var catalog = CreateCatalog();
        await catalog.RefreshAsync(_store, Ct);
        Assert.True(Directory.EnumerateDirectories(_cache).Any());

        await catalog.StopAsync(Ct);

        Assert.False(Directory.EnumerateDirectories(_cache).Any());
    }

    // Second review, point 1: the selector of QA, the candidate and the production deploy asks this very
    // selection, so a newer release of another series or a broken newest one hides nothing from either.
    [Fact]
    public async Task TheFinderAndTheAdoption_PickTheSameRelease_WhateverNewerArtifactsOfAnotherSeriesOrBrokenOnesSay()
    {
        var archive = LinuxArchive($"{S}.8");
        _store.Add(1, Commit, Release($"{S}.3", LinuxArchive($"{S}.3")));
        _store.Add(2, Commit, Release($"{NextMinor}.5", LinuxArchive($"{NextMinor}.5")));
        _store.Add(3, new string('b', 40), Release($"{S}.9", LinuxArchive($"{S}.9")));
        _store.Add(4, Commit, Release($"{S}.8", archive with { Dto = archive.Dto with { Sha256 = new string('0', 64) } }), [archive]);
        var catalog = CreateCatalog();
        var series = AgentReleaseCatalog.AgentSeries();

        var found = await catalog.FindAdoptableAsync(_store, series, Ct);
        await catalog.RefreshAsync(_store, Ct);

        Assert.Equal(1, found?.ArtifactId);
        Assert.Equal($"{S}.3", catalog.Current.SoftwareVersion);
        Assert.Equal(1, (await catalog.FindAdoptableAsync(_store, series, Ct))?.ArtifactId);
        Assert.Equal(2, (await catalog.FindAdoptableAsync(_store, new AgentReleaseSeries(series.Major, series.Minor + 1), Ct))?.ArtifactId);
        Assert.Null(await catalog.FindAdoptableAsync(_store, new AgentReleaseSeries(series.Major + 1, series.Minor), Ct));
    }

    // Second review, point 2: a disk or permission error on one release lets the older ones be adopted,
    // is said once, and the release is adopted once it can be read again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnreadableRelease_LetsTheOlderOneBeAdopted_AndIsAdoptedOnceReadable(bool permission)
    {
        _store.Add(1, Commit, Release($"{S}.1", LinuxArchive($"{S}.1")));
        _store.Add(2, Commit, Release($"{S}.2", LinuxArchive($"{S}.2")));
        _store.FailOpen(2, permission ? new UnauthorizedAccessException("denied") : new IOException("disk read error"));
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, Ct);
        await catalog.RefreshAsync(_store, Ct);

        Assert.Equal($"{S}.1", catalog.Current.SoftwareVersion);
        Assert.Equal(1, _logger.Count(LogLevel.Warning, "artifact 2 could not be read"));
        Assert.Equal(0, _logger.Count(LogLevel.Warning, "artifact 2 is refused"));

        _store.Heal(2);
        await catalog.RefreshAsync(_store, Ct);

        Assert.Equal($"{S}.2", catalog.Current.SoftwareVersion);
    }

    // Second review, point 5: the refusal is held against the record, not the id: a repaired row is retried.
    [Fact]
    public async Task ARefusedRecord_IsReadAgainOnceRepaired()
    {
        _store.Add(1, Commit, Release($"{S}.1", LinuxArchive($"{S}.1")));
        _store.Add(2, Commit, Release($"{S}.2", LinuxArchive($"{S}.2")));
        _store.Tamper(2, new string('0', 64), 0);
        var catalog = CreateCatalog();
        await catalog.RefreshAsync(_store, Ct);
        await catalog.RefreshAsync(_store, Ct);
        Assert.Equal($"{S}.1", catalog.Current.SoftwareVersion);
        Assert.Equal(1, _logger.Count(LogLevel.Warning, "artifact 2 is refused"));

        _store.Repair(2);
        await catalog.RefreshAsync(_store, Ct);

        Assert.Equal($"{S}.2", catalog.Current.SoftwareVersion);
    }

    // Second review, point 6: the adopted release is retained in the fleet of its own series.
    [Fact]
    public async Task TheAdoptedRelease_IsRetainedForItsSeries()
    {
        _store.Add(1, Commit, Release($"{S}.1", LinuxArchive($"{S}.1")));
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(_store, Ct);

        Assert.Equal([AgentReleaseCatalog.AgentSeries()], _store.RetainedSeries);
    }

    // Second review, point 4: a crash leaves its cache behind; the next process removes the ones no live
    // process holds, and only directories this catalog creates.
    [Fact]
    public async Task TheCachesACrashLeftBehind_AreSwept_AndNothingElse()
    {
        Directory.CreateDirectory(_cache);
        var crashed = Sibling(withMarker: true);
        var unmarkedOld = Sibling(withMarker: false, age: TimeSpan.FromHours(1));
        var unmarkedRecent = Sibling(withMarker: false, age: TimeSpan.Zero);
        var live = Sibling(withMarker: true);
        var foreign = Path.Combine(_cache, "keep-me");
        Directory.CreateDirectory(foreign);
        Directory.SetLastWriteTimeUtc(foreign, _time.GetUtcNow().UtcDateTime.AddDays(-1));
        await using (new FileStream(
                         Path.Combine(live, AgentReleaseCatalog.CacheOwnerFile), FileMode.Open, FileAccess.Write, FileShare.None))
        {
            await CreateCatalog().RefreshAsync(_store, Ct);
        }

        Assert.False(Directory.Exists(crashed));
        Assert.False(Directory.Exists(unmarkedOld));
        Assert.True(Directory.Exists(unmarkedRecent));
        Assert.True(Directory.Exists(live));
        Assert.True(Directory.Exists(foreign));
    }

    [Fact]
    public async Task TheCacheOfAnotherLiveCatalog_IsNeverSwept()
    {
        _store.Add(1, Commit, Release($"{S}.1", LinuxArchive($"{S}.1")));
        var first = CreateCatalog();
        await first.RefreshAsync(_store, Ct);
        var firstArchive = first.FindArchivePath($"aetheus-agent-linux-x64-v{S}.1.tar.gz");

        await CreateCatalog().RefreshAsync(_store, Ct);

        Assert.True(File.Exists(firstArchive));
        await first.StopAsync(Ct);
    }

    [Fact]
    public async Task TheSweep_LooksAtABoundedNumberOfCaches()
    {
        Directory.CreateDirectory(_cache);
        var crashed = Enumerable.Range(0, AgentReleaseCatalog.CacheSweepLimit + 5).Select(_ => Sibling(withMarker: true)).ToList();

        await CreateCatalog().RefreshAsync(_store, Ct);

        Assert.Equal(5, crashed.Count(Directory.Exists));
    }

    private string Sibling(bool withMarker, TimeSpan? age = null)
    {
        var directory = Path.Combine(_cache, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        if (withMarker)
            File.WriteAllText(Path.Combine(directory, AgentReleaseCatalog.CacheOwnerFile), string.Empty);
        else
            Directory.SetLastWriteTimeUtc(directory, _time.GetUtcNow().UtcDateTime - age!.Value);
        return directory;
    }

    [Fact]
    public void Development_OffersTheWorkingTreeAgentWithoutAPublication()
    {
        var catalog = CreateCatalog(environmentName: "Development");

        Assert.True(catalog.IsAvailable);
        Assert.Equal("development", catalog.Current.Commit);
    }

    private AgentReleaseCatalog CreateCatalog(string environmentName = "Production")
    {
        var catalog = AgentReleaseTestKit.CreateCatalog(_cache, _lock, _time, _logger, environmentName);
        _catalogs.Add(catalog);
        return catalog;
    }

    /// <summary>Rewrites the uncompressed size the local and central headers declare for one entry.</summary>
    private static byte[] ForgeUncompressedSize(byte[] zip, string entrySuffix, uint size)
    {
        var bytes = (byte[])zip.Clone();
        var name = Encoding.UTF8.GetBytes(entrySuffix);
        for (var i = 0; i + 46 < bytes.Length; i++)
        {
            var signature = BitConverter.ToUInt32(bytes, i);
            if (signature == 0x04034b50)
            {
                int nameLength = BitConverter.ToUInt16(bytes, i + 26);
                if (EndsWith(bytes, i + 30, nameLength, name))
                    BitConverter.TryWriteBytes(bytes.AsSpan(i + 22, 4), size);
            }
            else if (signature == 0x02014b50)
            {
                int nameLength = BitConverter.ToUInt16(bytes, i + 28);
                if (EndsWith(bytes, i + 46, nameLength, name))
                    BitConverter.TryWriteBytes(bytes.AsSpan(i + 24, 4), size);
            }
        }
        return bytes;
    }

    private static bool EndsWith(byte[] bytes, int start, int length, byte[] suffix) =>
        length >= suffix.Length
        && start + length <= bytes.Length
        && bytes.AsSpan(start + length - suffix.Length, suffix.Length).SequenceEqual(suffix);

    public void Dispose()
    {
        // Each catalog holds its cache marker open until disposed, as a live process does.
        foreach (var catalog in _catalogs)
            catalog.Dispose();
        if (Directory.Exists(_cache))
            Directory.Delete(_cache, recursive: true);
    }
}
