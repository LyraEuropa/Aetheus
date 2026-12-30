// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Data.Common;
using System.Reflection;
using System.Text.Json;
using Aetheus.Back.Components.Artifacts;
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore;
using NuGet.Versioning;

namespace Aetheus.Back.Components.AgentUpdate;

/// <summary>
/// The agent release offered to servers (ADR-062). The agent is no longer built with the backend: the
/// independent <c>aetheus-agent</c> pipeline publishes each release as an artifact of this instance,
/// and this catalog adopts the highest published version of this backend's agent series that speaks
/// its protocol. It looks again every <c>AgentReleases:RefreshSeconds</c> (two minutes by default), so
/// a new release is offered without deploying the backend. The adopted archives are unpacked, checked,
/// into a local cache the download endpoints serve; the artifact is marked deployed to the fleet of its
/// series so the retention sweep keeps it.
/// <para>
/// Both blue-green colours run this refresh on purpose: each process serves downloads from its own
/// cache, so each must adopt the release itself. The one shared write, the retention of the adopted
/// artifact, runs under the artifact's retention lock (the lock the expiry cleanup and the quota
/// eviction take), so the two colours and the cleanup never write that row at the same time.
/// </para>
/// <para>
/// The same selection answers <see cref="IAdoptableAgentReleaseFinder"/> for any series, so the
/// <c>adoptable-agent-release</c> restore selector picks exactly what a backend of that series adopts,
/// the adopted release included (a series never goes down: see <see cref="FindAdoptableAsync"/>).
/// </para>
/// <para>
/// Concurrency. The refresh loop and the finder (called by pipeline steps) run concurrently and share
/// only concurrent caches, so neither waits for the other's disk reads. The refresh is not reentrant (the
/// loop is its only production caller): a call that finds one running returns. Requests read
/// <c>_adopted</c> alone. Stopping or disposing cancels what is running, refuses what comes next with an
/// <see cref="ObjectDisposedException"/>, and removes the cache.
/// </para>
/// </summary>
internal sealed class AgentReleaseCatalog : BackgroundService, IAgentReleaseCatalog, IAdoptableAgentReleaseFinder
{
    private static readonly TimeSpan RetentionRenewal = TimeSpan.FromHours(12);

    // The marker a live process holds open in its own cache directory; see AgentReleaseCacheDirectory.
    internal const string CacheOwnerFile = AgentReleaseCacheDirectory.OwnerFile;

    // A sweep looks at no more abandoned caches than this, so a crowded cache root never delays a refresh.
    internal const int CacheSweepLimit = AgentReleaseCacheDirectory.SweepLimit;

    private readonly IServiceScopeFactory _scopes;
    private readonly IPostgresLeaderLease _operationLock;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AgentReleaseCatalog> _logger;
    private readonly AgentReleaseManifestDto _fallback;
    private readonly bool _development;
    private readonly AgentReleaseCacheDirectory _cache;
    private readonly AgentReleaseTrust _trust;
    private readonly TimeSpan _refreshInterval;

    // The agent series this backend adopts: major.minor of AetheusAgentVersionPrefix, embedded at build.
    private readonly AgentReleaseSeries _series;

    // Cancelled when the catalog stops or is disposed: what runs then ends, what comes next is refused.
    private readonly CancellationTokenSource _lifetime = new();

    // The caches the refresh and the finder share. Every cache is keyed on the artifact id AND the
    // SHA-256 and size the artifact store records, so a row repaired or replaced since is read again.
    private readonly ConcurrentDictionary<ReleaseKey, AgentReleaseManifestDto> _manifests = [];
    private readonly ConcurrentSet<ReleaseKey> _rejected = new();
    private readonly ConcurrentSet<ReleaseKey> _verified = new();
    private readonly ConcurrentSet<ReleaseKey> _otherSeriesReported = new();
    private readonly ConcurrentSet<ReleaseKey> _transientReported = new();
    private readonly ConcurrentSet<int> _missingReported = new();
    private bool? _unavailableReported;
    private volatile bool _stopping;
    private volatile AdoptedRelease? _adopted;
    private DateTimeOffset _retainedAt;
    private int _refreshing;
    private int _disposed;

    public AgentReleaseCatalog(
        IWebHostEnvironment environment,
        IConfiguration configuration,
        IServiceScopeFactory scopes,
        IPostgresLeaderLease operationLock,
        TimeProvider timeProvider,
        ILogger<AgentReleaseCatalog> logger,
        AgentReleaseTrust? trust = null)
    {
        // ADR-063: the keys compiled into this build; a build that lacks them fails here, at startup, not at the first release.
        _trust = trust ?? AgentReleaseTrust.Embedded;
        _scopes = scopes;
        _operationLock = operationLock;
        _timeProvider = timeProvider;
        _logger = logger;
        _development = environment.IsDevelopment();
        _fallback = _development ? BuildDevelopmentManifest() : BuildUnpublishedManifest();
        _cache = new AgentReleaseCacheDirectory(
            Path.Combine(AgentReleaseSourceSettings.CacheRoot(configuration), Guid.NewGuid().ToString("N")),
            timeProvider,
            logger);
        _refreshInterval = AgentReleaseSourceSettings.RefreshInterval(configuration);
        _series = AgentSeries();
    }

    /// <summary>The <c>AetheusAgentVersionPrefix</c> this backend was built with (assembly metadata), as
    /// <c>major.minor</c>. A build without it is a broken build: refused at startup, never "any series".</summary>
    internal static AgentReleaseSeries AgentSeries()
    {
        var prefix = typeof(AgentReleaseCatalog).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(attribute => attribute.Key == "AetheusAgentVersionPrefix")?.Value;
        return NuGetVersion.TryParse(prefix, out var version)
            ? AgentReleaseSeries.Of(version)
            : throw new InvalidOperationException(
                $"The backend assembly carries no valid AetheusAgentVersionPrefix metadata (got '{prefix}').");
    }

    public AgentReleaseManifestDto Current => _adopted?.Manifest ?? _fallback;

    public bool IsAvailable => _adopted is not null || _development;

    public string? FindArchivePath(string fileName)
    {
        var adopted = _adopted;
        if (adopted is null
            || !adopted.Manifest.Archives.Any(archive => string.Equals(archive.FileName, fileName, StringComparison.Ordinal)))
        {
            return null;
        }

        var path = Path.Combine(adopted.Directory, fileName);
        return File.Exists(path) ? path : null;
    }

    /// <summary>The release a backend of <paramref name="series"/> would adopt, by the catalog's own rule.
    /// For this backend's series that includes the adopted state: a series never goes down, so a release
    /// below the adopted one is never offered, and the adopted release itself is offered while no higher
    /// one passes every check. Another series has no adopted state here.</summary>
    public async Task<PublishedAgentReleaseArtifact?> FindAdoptableAsync(
        IPublishedAgentReleaseStore store, AgentReleaseSeries series, CancellationToken ct)
    {
        using var running = Begin(ct);
        var adopted = series == _series ? _adopted : null;
        foreach (var candidate in await ReadCandidatesAsync(store, series, reportOtherSeries: false, running.Token).ConfigureAwait(false))
        {
            if (adopted is not null && !adopted.IsSurpassedBy(candidate) && candidate.Artifact.ArtifactId != adopted.ArtifactId)
                continue;
            // The archives are checked exactly as the adoption checks them when it unpacks them.
            if (_verified.Contains(candidate.Key)
                || await CheckAsync(
                    store,
                    candidate.Artifact,
                    stream => PublishedAgentReleaseArchive.VerifyArchivesAsync(stream, candidate.Manifest, _trust, running.Token),
                    running.Token).ConfigureAwait(false))
            {
                _verified.Add(candidate.Key);
                return candidate.Artifact;
            }
        }
        return null;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_refreshInterval, _timeProvider);
        do
        {
            await RefreshFromStoreAsync(stoppingToken).ConfigureAwait(false);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        Shutdown();
        try
        {
            await base.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Even when the stop is cancelled or the refresh loop faulted: the cache is this
            // process's alone. A later call to the catalog is refused, never re-creating it.
            _cache.Dispose();
        }
    }

    public override void Dispose()
    {
        Shutdown();
        base.Dispose();
        _cache.Dispose();
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _lifetime.Dispose();
    }

    // Refuses every later call and cancels the ones running; safe to repeat, after a stop or a dispose.
    private void Shutdown()
    {
        _stopping = true;
        if (Volatile.Read(ref _disposed) == 0)
            _lifetime.Cancel();
    }

    // Claims the cache and ties the call to the catalog's lifetime. Nothing is created once stopping.
    private CancellationTokenSource Begin(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_stopping, this);
        _cache.Claim();
        return CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
    }

    private async Task RefreshFromStoreAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            await RefreshAsync(scope.ServiceProvider.GetRequiredService<IPublishedAgentReleaseStore>(), ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (IsTransientRefreshFailure(ex))
        {
            // Mandatory here: this loop is the only caller, and a disk, permission or database failure
            // escaping it would stop the refresh for the life of the process (or the host). The release
            // already adopted keeps being served; the next tick tries again.
            _logger.LogWarning(ex, "Agent release refresh failed; the current release stays {Version}", Current.SoftwareVersion);
        }
        catch (Exception ex) when (!_stopping && ex is not OperationCanceledException)
        {
            // Mandatory here too: any other exception is a defect, reported as an error, never taken for a
            // condition to wait out. Escaping ExecuteAsync would stop the whole backend (the host's default
            // BackgroundServiceExceptionBehavior), which serves far more than agent releases.
            _logger.LogError(ex, "Agent release refresh hit a defect; the current release stays {Version}", Current.SoftwareVersion);
        }
        catch (ObjectDisposedException ex) when (_stopping)
        {
            // The catalog is stopping: Begin refuses the call by design, and the loop ends at its next await.
            _logger.LogDebug(ex, "Agent release refresh skipped: the catalog is stopping");
        }
    }

    // What a refresh can meet and survive: the disk (cache, stored artifacts), the artifact store's
    // database, the git process that checks a commit's branch, and their timeouts.
    private static bool IsTransientRefreshFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or DbException or DbUpdateException or Win32Exception or TimeoutException;

    /// <summary>One refresh: adopts the highest valid published version above the adopted one. Not
    /// reentrant: a call that finds a refresh running returns, that one does the same work.</summary>
    internal async Task RefreshAsync(IPublishedAgentReleaseStore store, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0)
            return;
        try
        {
            using var running = Begin(ct);
            await AdoptHighestAsync(store, running.Token).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _refreshing, 0);
            ReportAvailability();
        }
    }

    private async Task AdoptHighestAsync(IPublishedAgentReleaseStore store, CancellationToken ct)
    {
        var adopted = _adopted;
        foreach (var candidate in await ReadCandidatesAsync(store, _series, reportOtherSeries: true, ct).ConfigureAwait(false))
        {
            if (adopted is not null && !adopted.IsSurpassedBy(candidate))
                break;
            // A directory of its own for each extraction: it is served only once it is complete.
            var directory = Path.Combine(_cache.Location, $"{candidate.Manifest.SoftwareVersion}-{Guid.NewGuid():N}");
            if (await CheckAsync(
                    store,
                    candidate.Artifact,
                    stream => PublishedAgentReleaseArchive.ExtractAsync(stream, candidate.Manifest, directory, _trust, ct),
                    ct).ConfigureAwait(false))
            {
                _verified.Add(candidate.Key);
                await AdoptAsync(store, candidate, directory, ct).ConfigureAwait(false);
                return;
            }
        }

        if (_adopted is { } current && _timeProvider.GetUtcNow() - _retainedAt >= RetentionRenewal)
            await RetainAsync(store, current.ArtifactId, ct).ConfigureAwait(false);
    }

    /// <summary>The listed releases of <paramref name="series"/> whose manifest passes every check, in
    /// adoption order: highest version first, then the newest artifact. A release that cannot be read
    /// now (missing file, disk or permission error) is left out of this pass only.</summary>
    private async Task<List<Candidate>> ReadCandidatesAsync(
        IPublishedAgentReleaseStore store, AgentReleaseSeries series, bool reportOtherSeries, CancellationToken ct)
    {
        var candidates = new List<Candidate>();
        foreach (var artifact in await store.ListAsync(ct).ConfigureAwait(false))
        {
            if (await ReadManifestAsync(store, artifact, ct).ConfigureAwait(false) is not { } manifest)
                continue;
            var candidate = new Candidate(artifact, manifest, NuGetVersion.Parse(manifest.SoftwareVersion));
            if (AgentReleaseSeries.Of(candidate.Version) == series)
                candidates.Add(candidate);
            else if (reportOtherSeries && _otherSeriesReported.Add(candidate.Key))
            {
                // Not a defect: a backend of that series adopts it. Said once, never offered here.
                _logger.LogWarning(
                    "Published agent release artifact {ArtifactId} ({Version}) is outside the {Series} series this backend adopts; it is not offered",
                    artifact.ArtifactId, manifest.SoftwareVersion, series.ToString());
            }
        }
        return [.. candidates
            .OrderByDescending(candidate => candidate.Version)
            .ThenByDescending(candidate => candidate.Artifact.CreatedAt)];
    }

    private async Task<AgentReleaseManifestDto?> ReadManifestAsync(
        IPublishedAgentReleaseStore store, PublishedAgentReleaseArtifact artifact, CancellationToken ct)
    {
        var key = ReleaseKey.Of(artifact);
        if (_rejected.Contains(key))
            return null;
        if (_manifests.TryGetValue(key, out var known))
            return known;

        AgentReleaseManifestDto? manifest = null;
        if (!await CheckAsync(
                store,
                artifact,
                async stream => manifest = await PublishedAgentReleaseArchive
                    .ReadManifestAsync(stream, artifact.Commit, ct)
                    .ConfigureAwait(false),
                ct).ConfigureAwait(false))
        {
            return null;
        }
        _manifests[key] = manifest!;
        return manifest;
    }

    /// <summary>Runs <paramref name="check"/> on a verified private copy of the artifact and classifies
    /// its failure: a defect of the release refuses it until its record changes; a missing file, a disk
    /// or a permission error leaves it to the next pass and lets the older releases be considered.</summary>
    private async Task<bool> CheckAsync(
        IPublishedAgentReleaseStore store,
        PublishedAgentReleaseArtifact artifact,
        Func<Stream, Task> check,
        CancellationToken ct)
    {
        var key = ReleaseKey.Of(artifact);
        try
        {
            var stream = await OpenVerifiedAsync(store, artifact, ct).ConfigureAwait(false);
            if (stream is null)
                return false;
            await using (stream.ConfigureAwait(false))
                await check(stream).ConfigureAwait(false);
            _transientReported.Remove(key);
            return true;
        }
        catch (Exception ex) when (IsReleaseDefect(ex))
        {
            Reject(key, ex);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Mandatory: one unreadable release must not stop the older ones from being considered.
            if (_transientReported.Add(key))
            {
                _logger.LogWarning(
                    "Published agent release artifact {ArtifactId} could not be read ({Reason}); it is tried again at the next refresh and the other releases are considered meanwhile",
                    artifact.ArtifactId, ex.Message);
            }
            return false;
        }
    }

    private async Task AdoptAsync(
        IPublishedAgentReleaseStore store, Candidate candidate, string directory, CancellationToken ct)
    {
        var previous = _adopted;
        var manifest = candidate.Manifest;
        _adopted = new AdoptedRelease(manifest, directory, candidate.Artifact.ArtifactId);
        _logger.LogInformation(
            "Adopted agent release {Version} (artifact {ArtifactId}, commit {Commit}, protocol {Protocol}, {ArchiveCount} archive(s)); previous: {Previous}",
            manifest.SoftwareVersion,
            candidate.Artifact.ArtifactId,
            manifest.Commit,
            manifest.ProtocolVersion,
            manifest.Archives.Count,
            previous?.Manifest.SoftwareVersion ?? "none");
        if (AgentReleaseSignatureState.IsUnsigned(manifest))
        {
            // R-20: adopted and offered, never silently: the servers and the update dialogs mark it "not signed".
            _logger.LogWarning(
                "Adopted agent release {Version} (artifact {ArtifactId}) is NOT SIGNED: its archives were checked for size and SHA-256 only, and agents install it marked unsigned",
                manifest.SoftwareVersion,
                candidate.Artifact.ArtifactId);
        }
        // ADR-062, amendment of 2026-12-16: adopted (the series never goes down), but never offered as an update while
        // its scanner manifest is not this backend's; the Servers page shows the agents as "scanner manifest incompatible".
        switch (AgentReleaseScannerManifest.Compare(manifest))
        {
            case AgentReleaseScannerManifestMatch.Differs:
                _logger.LogWarning(
                    "Adopted agent release {Version} (artifact {ArtifactId}) declares scanner manifest {ReleaseScannerManifest}, this backend runs {BackendScannerManifest}: no agent update to it is allowed",
                    manifest.SoftwareVersion,
                    candidate.Artifact.ArtifactId,
                    AgentReleaseScannerManifest.DeclaredSha256(manifest),
                    AgentReleaseScannerManifest.BackendSha256);
                break;
            // The transition exception (a release published before the amendment, which production adopts at every
            // backend start until the next agent release): normal operation, so Information, never a warning line.
            case AgentReleaseScannerManifestMatch.Unknown:
                _logger.LogInformation(
                    "Adopted agent release {Version} (artifact {ArtifactId}) attests no scanner manifest (declared: {ReleaseScannerManifest}): it is not offered to pipeline runners by update all",
                    manifest.SoftwareVersion,
                    candidate.Artifact.ArtifactId,
                    AgentReleaseScannerManifest.DeclaredSha256(manifest) ?? "none");
                break;
        }
        try
        {
            await RetainAsync(store, candidate.Artifact.ArtifactId, ct).ConfigureAwait(false);
        }
        finally
        {
            // The new release is served whether or not its retention was recorded (the next refresh
            // retries it), so the previous cache is no longer needed either way.
            if (previous is not null)
                _cache.Delete(previous.Directory);
        }
    }

    /// <summary>A private copy of the stored artifact, checked against the SHA-256 and size the artifact
    /// store recorded when the run published it, or null when its file is missing. A missing file is
    /// transient (a restore, a disk being remounted): reported once, and looked for again at each
    /// refresh. A file that no longer matches its record is a defect of that artifact.</summary>
    private async Task<Stream?> OpenVerifiedAsync(
        IPublishedAgentReleaseStore store, PublishedAgentReleaseArtifact artifact, CancellationToken ct)
    {
        var source = await store.OpenAsync(artifact.ArtifactId, ct).ConfigureAwait(false);
        if (source is null)
        {
            if (_missingReported.Add(artifact.ArtifactId))
            {
                _logger.LogWarning(
                    "Published agent release artifact {ArtifactId} has no stored file; it is looked for again at the next refresh",
                    artifact.ArtifactId);
            }
            return null;
        }

        _missingReported.Remove(artifact.ArtifactId);
        var copy = new FileStream(
            Path.Combine(_cache.Location, $"verify-{Guid.NewGuid():N}.zip"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        try
        {
            await using (source.ConfigureAwait(false))
            {
                await PublishedAgentReleaseArchive
                    .CopyVerifiedAsync(source, copy, artifact.Sha256, artifact.SizeBytes, ct)
                    .ConfigureAwait(false);
            }
            copy.Position = 0;
            return copy;
        }
        catch
        {
            // Mandatory: the copy is handed to the caller only when it is verified; otherwise it is
            // disposed here (which deletes it) and the failure goes on to be classified.
            await copy.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Says once, at each change, whether this instance has an agent release to offer.</summary>
    private void ReportAvailability()
    {
        var unavailable = !IsAvailable;
        if (_unavailableReported == unavailable)
            return;
        if (unavailable)
        {
            _logger.LogWarning(
                "No agent release is adoptable on this instance: agent updates and installer archives are unavailable until the aetheus-agent pipeline publishes one");
        }
        else if (_unavailableReported is true)
        {
            _logger.LogInformation("An agent release is adoptable again: {Version}", Current.SoftwareVersion);
        }
        _unavailableReported = unavailable;
    }

    private async Task RetainAsync(IPublishedAgentReleaseStore store, int artifactId, CancellationToken ct)
    {
        await _operationLock.RunSerializedAsync(
            ArtifactRetentionLock.For(artifactId),
            lockToken => store.RetainAsync(artifactId, _series, lockToken),
            ct).ConfigureAwait(false);
        _retainedAt = _timeProvider.GetUtcNow();
    }

    private void Reject(ReleaseKey key, Exception reason)
    {
        // Logged once: the same record is not read again. A row repaired or replaced since (another
        // SHA-256 or size) is another key, and is read afresh.
        _rejected.Add(key);
        _manifests.TryRemove(key, out _);
        _verified.Remove(key);
        _logger.LogWarning(
            "Published agent release artifact {ArtifactId} is refused and will not be offered until its record changes: {Reason}",
            key.ArtifactId,
            reason.Message);
    }

    // A defect of the artifact itself, which never changes under the same record: refused for it. A
    // disk, permission or database error is not one.
    private static bool IsReleaseDefect(Exception ex) =>
        ex is InvalidDataException or ValidationException or JsonException;

    private static AgentReleaseManifestDto BuildDevelopmentManifest()
    {
        // Development serves the agent built from the working tree (AgentDownloadsExtensions), whose
        // version is the assembly version of this build.
        var version = typeof(AgentReleaseCatalog).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        // Built from the same working tree as this backend, so with its scanner manifest.
        return FallbackManifest(version, "development") with
        {
            ScannerManifestSha256 = AgentReleaseScannerManifest.BackendSha256
        };
    }

    // Outside Development, before the first published release is adopted: no version a server could
    // be behind (every agent is at or above 0.0.0, so none is shown outdated) and no archive; the
    // update actions refuse through IsAvailable.
    private static AgentReleaseManifestDto BuildUnpublishedManifest() => FallbackManifest("0.0.0", "unpublished");

    private static AgentReleaseManifestDto FallbackManifest(string version, string commit) => new()
    {
        SoftwareVersion = version,
        ProtocolVersion = AgentProtocol.CurrentVersion,
        MinimumSupportedProtocol = AgentProtocol.MinimumSupportedVersion,
        MaximumSupportedProtocol = AgentProtocol.MaximumSupportedVersion,
        SoftwareCapabilities = [.. AgentCapabilities.SoftwareCapabilities],
        ProducedAtUtc = DateTime.UnixEpoch,
        Commit = commit
    };

    /// <summary>An artifact as the artifact store records it: a repaired or replaced row is another key.</summary>
    private readonly record struct ReleaseKey(int ArtifactId, string Sha256, long SizeBytes)
    {
        public static ReleaseKey Of(PublishedAgentReleaseArtifact artifact) =>
            new(artifact.ArtifactId, artifact.Sha256.ToLowerInvariant(), artifact.SizeBytes);
    }

    private sealed record Candidate(PublishedAgentReleaseArtifact Artifact, AgentReleaseManifestDto Manifest, NuGetVersion Version)
    {
        public ReleaseKey Key => ReleaseKey.Of(Artifact);
    }

    private sealed record AdoptedRelease(AgentReleaseManifestDto Manifest, string Directory, int ArtifactId)
    {
        /// <summary>True when <paramref name="candidate"/> is a higher version than this release: the
        /// only kind of release a series moves to (an equal or lower one never replaces it).</summary>
        public bool IsSurpassedBy(Candidate candidate) => candidate.Version > NuGetVersion.Parse(Manifest.SoftwareVersion);
    }

    /// <summary>A set safe to use from the refresh loop and the finder at once.</summary>
    private sealed class ConcurrentSet<T> where T : notnull
    {
        private readonly ConcurrentDictionary<T, byte> _items = [];

        public bool Add(T item) => _items.TryAdd(item, 0);

        public bool Contains(T item) => _items.ContainsKey(item);

        public bool Remove(T item) => _items.TryRemove(item, out _);
    }
}
