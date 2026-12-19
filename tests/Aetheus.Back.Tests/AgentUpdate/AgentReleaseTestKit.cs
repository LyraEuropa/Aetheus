// SPDX-License-Identifier: EUPL-1.2
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aetheus.Back.Components.AgentUpdate;
using Aetheus.Back.Services;
using Aetheus.Tests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Aetheus.Back.Tests;

/// <summary>What the tests of the agent release catalog (ADR-062) share: published releases as zips in
/// memory, shaped like the pipeline's artifact, and the real catalog built around them.</summary>
internal static class AgentReleaseTestKit
{
    internal const string Commit = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    /// <summary>The real catalog of the backend: nothing in it is a double but its collaborators.</summary>
    internal static AgentReleaseCatalog CreateCatalog(
        string cacheRoot,
        IPostgresLeaderLease operationLock,
        TimeProvider time,
        ILogger<AgentReleaseCatalog> logger,
        string environmentName = "Production",
        IServiceScopeFactory? scopes = null,
        AgentReleaseTrust? trust = null)
    {
        var environment = Substitute.For<IWebHostEnvironment>();
        environment.EnvironmentName.Returns(environmentName);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AgentReleases:CachePath"] = cacheRoot })
            .Build();
        return new AgentReleaseCatalog(
            environment, configuration, scopes ?? Substitute.For<IServiceScopeFactory>(), operationLock, time, logger,
            trust ?? SigningKey.Trust);
    }

    internal static (AgentReleaseArchiveDto Dto, byte[] Bytes) LinuxArchive(string version) =>
        Archive($"aetheus-agent-linux-x64-v{version}.tar.gz", Encoding.UTF8.GetBytes($"agent {version}"));

    internal static (AgentReleaseArchiveDto Dto, byte[] Bytes) Archive(string fileName, byte[] bytes) => (
        new AgentReleaseArchiveDto
        {
            Platform = "linux",
            Architecture = "x64",
            FileName = fileName,
            SizeBytes = bytes.Length,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes))
        },
        bytes);

    /// <summary>The throwaway key the catalogs of these tests trust (ADR-063): the pipeline signs with it in
    /// <see cref="Release"/>, and <see cref="CreateCatalog"/> embeds only its public half.</summary>
    internal static AgentReleaseTestKey SigningKey { get; } = new();

    /// <summary>A published release. The archive is signed by <paramref name="signer"/> (default
    /// <see cref="SigningKey"/>) over the bytes given, as the pipeline signs what it built, unless
    /// <paramref name="unsigned"/>.</summary>
    internal static (AgentReleaseManifestDto Manifest, (AgentReleaseArchiveDto Dto, byte[] Bytes)[] Archives) Release(
        string version,
        (AgentReleaseArchiveDto Dto, byte[] Bytes) archive,
        int minimumSupportedProtocol = AgentProtocol.MinimumSupportedVersion,
        int maximumSupportedProtocol = AgentProtocol.MaximumSupportedVersion,
        AgentReleaseTestKey? signer = null,
        bool unsigned = false)
    {
        var published = unsigned ? archive : (Dto: (signer ?? SigningKey).Sign(archive.Dto, version, Commit, archive.Bytes), archive.Bytes);
        return (
            new AgentReleaseManifestDto
            {
                SoftwareVersion = version,
                ProtocolVersion = AgentProtocol.CurrentVersion,
                MinimumSupportedProtocol = minimumSupportedProtocol,
                MaximumSupportedProtocol = maximumSupportedProtocol,
                SoftwareCapabilities = AgentCapabilities.SoftwareCapabilities.Order(StringComparer.Ordinal).ToList(),
                Archives = [published.Dto],
                ProducedAtUtc = new DateTime(2026, 11, 16, 7, 0, 0, DateTimeKind.Utc),
                Commit = Commit
            },
            [published]);
    }

    internal static byte[] Zip(params (string Name, byte[] Bytes)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in entries)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(bytes);
            }
        }
        return buffer.ToArray();
    }

    internal sealed class CapturingLogger : ILogger<AgentReleaseCatalog>
    {
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public int Count(LogLevel level, string fragment) =>
            _entries.Count(entry => entry.Level == level && entry.Message.Contains(fragment, StringComparison.Ordinal));

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _entries.Add((logLevel, formatter(state, exception)));
    }

    // Runs the protected write, as the PostgreSQL advisory lock does once it holds the lock.
    internal static IPostgresLeaderLease RunningLock()
    {
        var operationLock = Substitute.For<IPostgresLeaderLease>();
        operationLock.RunSerializedAsync(Arg.Any<string>(), Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(1)(call.ArgAt<CancellationToken>(2)));
        return operationLock;
    }

    /// <summary>The artifact store as zips in memory, shaped like the pipeline's artifact.</summary>
    internal sealed class FakeAgentReleaseStore : IPublishedAgentReleaseStore
    {
        private readonly List<PublishedAgentReleaseArtifact> _artifacts = [];
        private readonly Dictionary<int, byte[]> _zips = [];
        private readonly Dictionary<int, int> _opens = [];

        public List<int> Retained { get; } = [];

        public List<AgentReleaseSeries> RetainedSeries { get; } = [];

        private readonly Dictionary<int, Exception> _openFailures = [];

        /// <summary>Opening the artifact throws <paramref name="failure"/> (a disk or permission error)
        /// until <see cref="Heal"/>.</summary>
        public void FailOpen(int artifactId, Exception failure) => _openFailures[artifactId] = failure;

        public void Heal(int artifactId) => _openFailures.Remove(artifactId);

        /// <summary>Records again the SHA-256 and size of the stored file, as a repaired row would.</summary>
        public void Repair(int artifactId)
        {
            var index = _artifacts.FindIndex(artifact => artifact.ArtifactId == artifactId);
            var zip = _zips[artifactId];
            _artifacts[index] = _artifacts[index] with
            {
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(zip)),
                SizeBytes = zip.Length
            };
        }

        // The manifest read opens the artifact once; every further open is an extraction.
        public int Extractions(int artifactId) => _opens.GetValueOrDefault(artifactId) - 1;

        public void Add(
            int artifactId,
            string commit,
            (AgentReleaseManifestDto Manifest, (AgentReleaseArchiveDto Dto, byte[] Bytes)[] Archives) release,
            (AgentReleaseArchiveDto Dto, byte[] Bytes)[]? stored = null)
        {
            var entries = new List<(string, byte[])>
            {
                (PublishedAgentReleaseArchive.Folder + PublishedAgentReleaseArchive.ManifestName,
                    JsonSerializer.SerializeToUtf8Bytes(release.Manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web))),
                (".pipeline-artifacts/source-commit", Encoding.UTF8.GetBytes(commit + "\n"))
            };
            entries.AddRange((stored ?? release.Archives).Select(archive =>
                (PublishedAgentReleaseArchive.Folder + archive.Dto.FileName, archive.Bytes)));
            AddRaw(artifactId, commit, Zip([.. entries]));
        }

        public void AddRaw(int artifactId, string commit, byte[] zip)
        {
            _artifacts.Insert(0, new PublishedAgentReleaseArtifact(
                artifactId, commit, DateTime.UtcNow, "develop", 5, "aetheus",
                Convert.ToHexStringLower(SHA256.HashData(zip)), zip.Length));
            _zips[artifactId] = zip;
        }

        private readonly HashSet<int> _hidden = [];

        public bool FailRetain { get; set; }

        public void Hide(int artifactId) => _hidden.Add(artifactId);

        public void Unhide(int artifactId) => _hidden.Remove(artifactId);

        /// <summary>Changes what the artifact store recorded, as if the stored file had changed since.</summary>
        public void Tamper(int artifactId, string? recordedSha256, long sizeDelta)
        {
            var index = _artifacts.FindIndex(artifact => artifact.ArtifactId == artifactId);
            var artifact = _artifacts[index];
            _artifacts[index] = artifact with
            {
                Sha256 = recordedSha256 ?? artifact.Sha256,
                SizeBytes = artifact.SizeBytes + sizeDelta
            };
        }

        /// <summary>Listing fails with this until it is cleared (the artifact store database is down).</summary>
        public Exception? ListFailure { get; set; }

        /// <summary>The artifact leaves the listing, as an expired or deleted one does.</summary>
        public void Remove(int artifactId) => _artifacts.RemoveAll(artifact => artifact.ArtifactId == artifactId);

        /// <summary>The listing blocks until the token is cancelled, after signalling that it started.</summary>
        public TaskCompletionSource? ListStarted { get; set; }

        public async Task<IReadOnlyList<PublishedAgentReleaseArtifact>> ListAsync(CancellationToken ct)
        {
            if (ListFailure is not null)
                throw ListFailure;
            if (ListStarted is not null)
            {
                ListStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            }
            return [.. _artifacts];
        }

        public Task<Stream?> OpenAsync(int artifactId, CancellationToken ct)
        {
            if (_openFailures.TryGetValue(artifactId, out var failure))
                return Task.FromException<Stream?>(failure);
            _opens[artifactId] = _opens.GetValueOrDefault(artifactId) + 1;
            return Task.FromResult<Stream?>(
                !_hidden.Contains(artifactId) && _zips.TryGetValue(artifactId, out var zip) ? new MemoryStream(zip) : null);
        }

        public Task RetainAsync(int artifactId, AgentReleaseSeries series, CancellationToken ct)
        {
            if (FailRetain)
                throw new IOException("artifact store unavailable");
            Retained.Add(artifactId);
            RetainedSeries.Add(series);
            return Task.CompletedTask;
        }
    }
}
