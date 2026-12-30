// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel;
using System.Data.Common;
using System.Security.Cryptography;
using Aetheus.Back.Components.AgentUpdate;
using Aetheus.Back.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using static Aetheus.Back.Tests.AgentReleaseTestKit;

namespace Aetheus.Back.Tests;

/// <summary>What keeps the agent release catalog (ADR-062) correct around its edges: how its cache is
/// owned and swept, what it does when it is stopped or disposed while in use, which failures its refresh
/// loop survives, and how the finder reads the adopted state.</summary>
public sealed class AgentReleaseCatalogLifecycleTests : IDisposable
{
    private static readonly string S = $"{AgentReleaseCatalog.AgentSeries().Major}.{AgentReleaseCatalog.AgentSeries().Minor}";
    private static readonly string NextMinor = $"{AgentReleaseCatalog.AgentSeries().Major}.{AgentReleaseCatalog.AgentSeries().Minor + 1}";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"aetheus-release-lifecycle-{Guid.NewGuid():N}");
    private readonly FakeAgentReleaseStore _store = new();
    private readonly CapturingLogger _logger = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 17, 8, 0, 0, TimeSpan.Zero));
    private readonly List<AgentReleaseCatalog> _catalogs = [];
    private readonly List<IDisposable> _held = [];

    public void Dispose()
    {
        foreach (var held in _held)
            held.Dispose();
        foreach (var catalog in _catalogs)
            catalog.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private AgentReleaseCatalog Catalog(IServiceScopeFactory? scopes = null)
    {
        var catalog = CreateCatalog(_root, RunningLock(), _time, _logger, scopes: scopes);
        _catalogs.Add(catalog);
        return catalog;
    }

    // ---- the cache marker -------------------------------------------------------------------------

    [Fact]
    public void TheOwnerMarker_IsCreatedAtomically_SoASecondClaimerOfTheSameDirectoryFails()
    {
        var location = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        var first = new AgentReleaseCacheDirectory(location, _time, NullLogger.Instance);
        var second = new AgentReleaseCacheDirectory(location, _time, NullLogger.Instance);
        _held.Add(first);

        first.Claim();

        Assert.Throws<IOException>(second.Claim);
        Assert.True(File.Exists(Path.Combine(location, AgentReleaseCacheDirectory.OwnerFile)));
    }

    [Fact]
    public async Task TheSweep_FiltersTheAbandonedCachesBeforeBoundingTheirNumber()
    {
        Directory.CreateDirectory(_root);
        // More live caches than the bound, named so that they come first in any listing: a bound applied
        // to the listing, before the filter, would never reach the abandoned ones behind them.
        for (var i = 0; i < AgentReleaseCatalog.CacheSweepLimit + 10; i++)
        {
            var live = Path.Combine(_root, i.ToString("x32"));
            Directory.CreateDirectory(live);
            _held.Add(new FileStream(
                Path.Combine(live, AgentReleaseCatalog.CacheOwnerFile),
                FileMode.CreateNew, FileAccess.Write, FileShare.None));
        }
        var abandoned = Enumerable.Range(0, 3).Select(i =>
        {
            var directory = Path.Combine(_root, "f" + i.ToString("x31"));
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, AgentReleaseCatalog.CacheOwnerFile), string.Empty);
            return directory;
        }).ToList();

        await Catalog().RefreshAsync(_store, Ct);

        Assert.All(abandoned, directory => Assert.False(Directory.Exists(directory)));
        Assert.Equal(AgentReleaseCatalog.CacheSweepLimit + 10, Directory.EnumerateDirectories(_root)
            .Count(directory => Path.GetFileName(directory).StartsWith("00000000", StringComparison.Ordinal)));
    }

    // ---- stop and dispose -------------------------------------------------------------------------

    [Fact]
    public async Task AfterTheStop_EveryCallIsRefused_AndTheCacheIsNeverCreatedAgain()
    {
        _store.Add(1, Commit, Release($"{S}.1", LinuxArchive($"{S}.1")));
        var catalog = Catalog();
        await catalog.RefreshAsync(_store, Ct);
        await catalog.StopAsync(Ct);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => catalog.FindAdoptableAsync(_store, AgentReleaseCatalog.AgentSeries(), Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => catalog.RefreshAsync(_store, Ct));

        Assert.False(Directory.EnumerateDirectories(_root).Any());
    }

    [Fact]
    public async Task DisposingAfterTheStop_AndDisposingTwice_AreSafe()
    {
        _store.Add(1, Commit, Release($"{S}.1", LinuxArchive($"{S}.1")));
        var catalog = Catalog();
        await catalog.RefreshAsync(_store, Ct);
        await catalog.StopAsync(Ct);

        var failure = Record.Exception(() =>
        {
            catalog.Dispose();
            catalog.Dispose();
        });

        Assert.Null(failure);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => catalog.FindAdoptableAsync(_store, AgentReleaseCatalog.AgentSeries(), Ct));
    }

    [Fact]
    public async Task ADisposeWithoutAStop_RemovesTheCache_AndRefusesWhatComesNext()
    {
        _store.Add(1, Commit, Release($"{S}.1", LinuxArchive($"{S}.1")));
        var catalog = Catalog();
        await catalog.RefreshAsync(_store, Ct);

        catalog.Dispose();

        Assert.False(Directory.EnumerateDirectories(_root).Any());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => catalog.RefreshAsync(_store, Ct));
    }

    [Fact]
    public async Task AFinderRunningWhenTheCatalogStops_IsCancelled()
    {
        _store.ListStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = Catalog();
        var finding = catalog.FindAdoptableAsync(_store, AgentReleaseCatalog.AgentSeries(), Ct);
        await _store.ListStarted.Task.WaitAsync(Ct);

        await catalog.StopAsync(Ct);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => finding);
    }

    // ---- the refresh loop -------------------------------------------------------------------------

    [Theory]
    [InlineData("io")]
    [InlineData("permission")]
    [InlineData("database")]
    [InlineData("process")]
    [InlineData("timeout")]
    public async Task ATransientFailure_IsLoggedAndTheRefreshLoopSurvivesIt(string kind)
    {
        _store.ListFailure = kind switch
        {
            "io" => new IOException("disk"),
            "permission" => new UnauthorizedAccessException("denied"),
            "database" => new TestDbException(),
            "process" => new Win32Exception("git is not installed"),
            _ => new TimeoutException("git took too long")
        };
        var catalog = Catalog(ScopesOf(_store));

        await catalog.StartAsync(Ct);

        await WaitUntilAsync(() => _logger.Count(LogLevel.Warning, "Agent release refresh failed") == 1);
        Assert.False(catalog.ExecuteTask!.IsCompleted);
        Assert.Equal(1, _logger.Count(LogLevel.Warning, "Agent release refresh failed"));
        await catalog.StopAsync(Ct);
    }

    // A defect is reported as an error, never as a transient failure, and never stops the whole backend
    // (escaping ExecuteAsync would, through the host's default BackgroundServiceExceptionBehavior).
    [Fact]
    public async Task AnyOtherFailure_IsReportedAsADefect_AndNeverStopsTheBackend()
    {
        _store.ListFailure = new InvalidOperationException("a defect, not a condition to wait out");
        var catalog = Catalog(ScopesOf(_store));

        await catalog.StartAsync(Ct);

        await WaitUntilAsync(() => _logger.Count(LogLevel.Error, "Agent release refresh hit a defect") == 1);
        Assert.False(catalog.ExecuteTask!.IsCompleted);
        Assert.Equal(0, _logger.Count(LogLevel.Warning, "Agent release refresh failed"));
        await catalog.StopAsync(Ct);
    }

    // ---- the finder and the adopted state ---------------------------------------------------------

    // The catalog never goes down within its series: when the adopted release is no longer published, an
    // older one is not offered, so the pipeline tests the release the fleet is actually served.
    [Fact]
    public async Task TheFinder_NeverOffersAReleaseBelowTheAdoptedOne()
    {
        _store.Add(1, Commit, Release($"{S}.3", LinuxArchive($"{S}.3")));
        _store.Add(2, Commit, Release($"{S}.5", LinuxArchive($"{S}.5")));
        var catalog = Catalog();
        var series = AgentReleaseCatalog.AgentSeries();
        await catalog.RefreshAsync(_store, Ct);
        Assert.Equal($"{S}.5", catalog.Current.SoftwareVersion);
        Assert.Equal(2, (await catalog.FindAdoptableAsync(_store, series, Ct))?.ArtifactId);

        _store.Remove(2);

        Assert.Null(await catalog.FindAdoptableAsync(_store, series, Ct));
        Assert.Equal($"{S}.5", catalog.Current.SoftwareVersion);
    }

    [Fact]
    public async Task TheFinder_OffersAHigherPublishedReleaseThanTheAdoptedOne_BeforeTheNextRefresh()
    {
        _store.Add(1, Commit, Release($"{S}.3", LinuxArchive($"{S}.3")));
        var catalog = Catalog();
        var series = AgentReleaseCatalog.AgentSeries();
        await catalog.RefreshAsync(_store, Ct);

        _store.Add(2, Commit, Release($"{S}.4", LinuxArchive($"{S}.4")));

        Assert.Equal(2, (await catalog.FindAdoptableAsync(_store, series, Ct))?.ArtifactId);
        await catalog.RefreshAsync(_store, Ct);
        Assert.Equal($"{S}.4", catalog.Current.SoftwareVersion);
    }

    // The true cause of a red run of the test above (2026-12-29): the refresh skipped a valid release because
    // another process (an antivirus, an indexer) was reading a file it had just unpacked, which made Windows
    // refuse the rename that ended the extraction. The reader here shares everything, as those programs do.
    [Fact]
    public async Task AnExtraction_SucceedsWhileAnotherProcessReadsAnUnpackedFile()
    {
        var first = LinuxArchive($"{S}.1");
        var second = Archive("aetheus-agent-linux-arm64.tar.gz", RandomNumberGenerator.GetBytes(300_000));
        var manifest = Release($"{S}.1", first, unsigned: true).Manifest with
        {
            Archives = [first.Dto, second.Dto with { Architecture = "arm64" }]
        };
        var zip = Zip(
            (PublishedAgentReleaseArchive.Folder + first.Dto.FileName, first.Bytes),
            (PublishedAgentReleaseArchive.Folder + second.Dto.FileName, second.Bytes));
        Directory.CreateDirectory(_root);
        await using var artifact = new ReaderOpeningStream(zip, _root, first.Dto.FileName, _held);
        var directory = Path.Combine(_root, "release");

        await PublishedAgentReleaseArchive.ExtractAsync(artifact, manifest, directory, SigningKey.Trust, Ct);

        Assert.True(artifact.HasReader);
        Assert.Equal(second.Bytes, await File.ReadAllBytesAsync(Path.Combine(directory, second.Dto.FileName), Ct));
    }

    [Fact]
    public async Task TheFinder_ForAnotherSeries_IgnoresTheAdoptedState()
    {
        _store.Add(1, Commit, Release($"{S}.5", LinuxArchive($"{S}.5")));
        _store.Add(2, Commit, Release($"{NextMinor}.1", LinuxArchive($"{NextMinor}.1")));
        var catalog = Catalog();
        var series = AgentReleaseCatalog.AgentSeries();
        await catalog.RefreshAsync(_store, Ct);

        var other = await catalog.FindAdoptableAsync(_store, new AgentReleaseSeries(series.Major, series.Minor + 1), Ct);

        Assert.Equal(2, other?.ArtifactId);
    }

    // The refresh loop runs on its own: the first refresh is awaited by what it logs, never by a fixed delay.
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10, Ct);
    }

    private static IServiceScopeFactory ScopesOf(FakeAgentReleaseStore store) =>
        new ServiceCollection()
            .AddSingleton<IPublishedAgentReleaseStore>(store)
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();

    private sealed class TestDbException : DbException;

    /// <summary>The artifact, which opens <paramref name="fileName"/> for reading as soon as it is unpacked anywhere
    /// under <paramref name="root"/>. The reader outlives this stream: <paramref name="held"/> closes it.</summary>
    private sealed class ReaderOpeningStream(byte[] content, string root, string fileName, List<IDisposable> held)
        : MemoryStream(content)
    {
        public bool HasReader { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            OpenReader();
            return base.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            OpenReader();
            return base.Read(buffer);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            OpenReader();
            return base.ReadAsync(buffer, cancellationToken);
        }

        // A file with content is closed by the extraction: it is written in one piece, when its stream is disposed.
        private void OpenReader()
        {
            if (HasReader || new DirectoryInfo(root).EnumerateFiles(fileName, SearchOption.AllDirectories)
                    .FirstOrDefault(file => file.Length > 0) is not { } unpacked)
            {
                return;
            }
            held.Add(unpacked.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            HasReader = true;
        }
    }
}
