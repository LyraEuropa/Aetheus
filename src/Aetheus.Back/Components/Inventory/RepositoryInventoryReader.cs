// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using Aetheus.Back.Components.VulnerabilityWatch;
using Microsoft.Extensions.Options;

namespace Aetheus.Back.Components.Inventory;

/// <summary>One revision read. <see cref="Result"/> is null when its manifests are those already known.</summary>
internal sealed record RepositoryInventory(string CommitSha, string Fingerprint, InventoryBuildResult? Result);

/// <summary>
/// Reads the manifests of one revision, one at a time and within their limits. A manifest that cannot be
/// read makes the inventory partial and says why; it never reads as a package-free file.
/// </summary>
internal sealed class RepositoryInventoryReader(
    IProjectSourceReader source,
    IOptions<VulnerabilityWatchOptions> options,
    ILogger<RepositoryInventoryReader> logger)
{
    /// <summary>Raised when a parser reads more than before, so the next pass reads again what it skipped: the fingerprint starts from it,
    /// and an unchanged fingerprint is not read again. 3: the central transitive pins of <c>Directory.Packages.props</c>, every pin of every
    /// such file, the imports and project references of every MSBuild file, the lock file NuGet uses for each project, and the links of the
    /// tree (R14-2 and its verifications; version 3 never shipped before them, so it is not raised again).</summary>
    internal const string ParserVersion = "3";

    private static readonly byte[] ByteOrderMark = [0xEF, 0xBB, 0xBF];

    private readonly VulnerabilityWatchOptions _options = options.Value;

    public async Task<RepositoryInventory?> ReadAsync(int repositoryId, string revision, string? knownFingerprint, CancellationToken ct)
    {
        var tree = await source.ReadTreeAsync(repositoryId, revision, ct).ConfigureAwait(false);
        if (tree is null) return null;
        var manifests = Manifests(tree);
        var fingerprint = Fingerprint(manifests, ParserVersion);
        if (string.Equals(fingerprint, knownFingerprint, StringComparison.Ordinal))
            return new RepositoryInventory(tree.CommitSha, fingerprint, null);

        var collector = new ManifestCollector(manifests);
        var plan = collector.Plan();
        foreach (var manifest in plan.Take(_options.MaxManifestFiles))
            await ReadManifestAsync(repositoryId, tree.CommitSha, manifest, collector, ct).ConfigureAwait(false);
        collector.CompleteTransitivePins();
        if (plan.Count > _options.MaxManifestFiles) collector.Gaps.Add(new InventoryGap(InventoryGapCodes.FileLimit));
        // An imported or unread MSBuild file, a solution or a link states no package: alone, it is no manifest.
        if (manifests.TrueForAll(manifest => manifest.Kind is ManifestKind.MsBuildImport or ManifestKind.MsBuildOpaque or ManifestKind.LinkedContent
                                     or ManifestKind.Solution))
            collector.Gaps.Add(new InventoryGap(InventoryGapCodes.NoManifest));

        var result = InventoryBuilder.Build(collector.Entries, collector.Gaps, collector.DirectNames, _options.MaxInventoryItems);
        return new RepositoryInventory(tree.CommitSha, fingerprint, result);
    }

    private async Task ReadManifestAsync(
        int repositoryId, string commitSha, ManifestFile manifest, ManifestCollector collector, CancellationToken ct)
    {
        var stream = await source.OpenFileAsync(repositoryId, commitSha, manifest.Path, ct).ConfigureAwait(false);
        if (stream is null)
        {
            collector.Gaps.Add(new InventoryGap(InventoryGapCodes.Unreadable, manifest.Technology));
            return;
        }

        var content = await ReadBoundedAsync(stream, ct).ConfigureAwait(false);
        if (content is null)
        {
            collector.Gaps.Add(new InventoryGap(InventoryGapCodes.FileTooLarge, manifest.Technology));
            return;
        }

        try
        {
            collector.Read(manifest, content);
        }
        catch (Exception exception) when (exception is JsonException or XmlException or InvalidOperationException)
        {
            logger.LogWarning(exception, "Inventory of repository {Repository}: {Path} cannot be read", repositoryId, manifest.Path);
            collector.Gaps.Add(new InventoryGap(InventoryGapCodes.Unreadable, manifest.Technology));
        }
    }

    /// <summary>Null when the file is over its limit. The byte order mark is dropped: the JSON reader refuses it.</summary>
    private async Task<byte[]?> ReadBoundedAsync(Stream stream, CancellationToken ct)
    {
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[81_920];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > _options.MaxManifestBytes) return null;
                await buffer.WriteAsync(chunk.AsMemory(0, read), ct).ConfigureAwait(false);
            }

            var content = buffer.ToArray();
            return content.AsSpan().StartsWith(ByteOrderMark) ? content[ByteOrderMark.Length..] : content;
        }
    }

    /// <summary>The manifests of a tree, its links included (a submodule or a symbolic link is content not read, see
    /// <see cref="ManifestKind.LinkedContent"/>), in path order: what the fingerprint is made of.</summary>
    internal static List<ManifestFile> Manifests(ProjectSourceTree tree) =>
        [.. tree.Files
            .Select(file => (file, kind: ManifestCatalog.Classify(file.Path)))
            .Where(item => item.kind is not null)
            .Select(item => new ManifestFile(item.file.Path, item.file.BlobId, item.kind!.Value))
            .Concat((tree.Links ?? []).Select(link => new ManifestFile(link.Path, link.BlobId, ManifestKind.LinkedContent)))
            .OrderBy(manifest => manifest.Path, StringComparer.Ordinal)];

    internal static string Fingerprint(IEnumerable<ManifestFile> manifests, string parserVersion)
    {
        var text = new StringBuilder(parserVersion);
        foreach (var manifest in manifests) text.Append('\n').Append(manifest.Path).Append(' ').Append(manifest.BlobId);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}
