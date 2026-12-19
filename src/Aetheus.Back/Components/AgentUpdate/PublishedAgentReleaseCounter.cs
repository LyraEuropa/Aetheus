// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;
using System.Text.Json;
using NuGet.Versioning;

namespace Aetheus.Back.Components.AgentUpdate;

/// <summary>
/// The agent's own release counter (ADR-062): the highest version of a series among the agent release
/// artifacts the source pipelines published (<c>aetheus-agent</c> and <c>aetheus-agent-release-fast</c>),
/// adopted or not, signed or not, compatible with this backend's protocol or not. The two agent pipelines read it
/// (<c>/downloads/agent-release-counter.json</c>) and number their next release one past it, so the agent counts
/// by itself, independently of the backend's version.
/// <para>
/// It reads each artifact's manifest as published (<see cref="PublishedAgentReleaseArchive.ReadRawManifestAsync"/>),
/// without the checks an adoption makes: a release the catalog refuses still owns its number. An artifact that is
/// not a release at all (no manifest, not JSON, no version) owns none and is skipped; a file that cannot be read
/// (disk or permission error) fails the call, because skipping it could hand out a number already published.
/// Only what the store lists counts: the newest ten artifacts, so a release the retention sweep deleted frees its
/// number, which is why the pipelines also take the release the backend serves into account.
/// </para>
/// </summary>
internal sealed class PublishedAgentReleaseCounter
{
    private readonly ConcurrentDictionary<ArtifactKey, NuGetVersion?> _versions = new();

    /// <summary>The highest version of <paramref name="series"/> among the published artifacts, or null when none.</summary>
    internal async Task<NuGetVersion?> LatestAsync(
        IPublishedAgentReleaseStore store, AgentReleaseSeries series, CancellationToken ct)
    {
        var listed = await store.ListAsync(ct).ConfigureAwait(false);
        var keys = listed.Select(ArtifactKey.Of).ToHashSet();
        foreach (var known in _versions.Keys.Where(key => !keys.Contains(key)))
            _versions.TryRemove(known, out _);

        NuGetVersion? latest = null;
        foreach (var artifact in listed)
        {
            var key = ArtifactKey.Of(artifact);
            if (!_versions.TryGetValue(key, out var version))
            {
                version = await ReadVersionAsync(store, artifact.ArtifactId, ct).ConfigureAwait(false);
                _versions[key] = version;
            }
            if (version is not null && AgentReleaseSeries.Of(version) == series && (latest is null || version > latest))
                latest = version;
        }
        return latest;
    }

    private static async Task<NuGetVersion?> ReadVersionAsync(IPublishedAgentReleaseStore store, int artifactId, CancellationToken ct)
    {
        var stored = await store.OpenAsync(artifactId, ct).ConfigureAwait(false);
        if (stored is null)
            return null;

        var source = stored;
        FileStream? temporary = null;
        try
        {
            if (!stored.CanSeek)
            {
                temporary = new FileStream(
                    Path.Combine(Path.GetTempPath(), $"aetheus-agent-counter-{Guid.NewGuid():N}.zip"),
                    FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920,
                    FileOptions.Asynchronous | FileOptions.DeleteOnClose);
                await stored.CopyToAsync(temporary, ct).ConfigureAwait(false);
                temporary.Position = 0;
                source = temporary;
            }
            var manifest = await PublishedAgentReleaseArchive.ReadRawManifestAsync(source, ct).ConfigureAwait(false);
            return NuGetVersion.TryParse(manifest.SoftwareVersion, out var version) ? version : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            // Mandatory: an artifact that is not an agent release owns no number, and must not stop the others from counting.
            return null;
        }
        finally
        {
            await stored.DisposeAsync().ConfigureAwait(false);
            if (temporary is not null)
                await temporary.DisposeAsync().ConfigureAwait(false);
        }
    }

    private readonly record struct ArtifactKey(int ArtifactId, string Sha256, long SizeBytes)
    {
        public static ArtifactKey Of(PublishedAgentReleaseArtifact artifact) =>
            new(artifact.ArtifactId, artifact.Sha256, artifact.SizeBytes);
    }
}
