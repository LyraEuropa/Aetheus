// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using NuGet.Versioning;

namespace Aetheus.Back.Components.AgentUpdate;

/// <summary>
/// Reads and unpacks an agent release artifact of the <c>aetheus-agent</c> pipeline (ADR-062): a zip
/// whose <c>.pipeline-artifacts/agent-release/</c> folder holds <c>agent-release-manifest.json</c> and
/// the archives it declares. Every check the backend used to make at startup on the release baked
/// into its image is made here, on each published release, before it is offered to a server.
/// </summary>
internal static class PublishedAgentReleaseArchive
{
    internal const string Folder = ".pipeline-artifacts/agent-release/";
    internal const string ManifestName = "agent-release-manifest.json";

    // A manifest is a few hundred bytes; anything this large is not one.
    private const long MaxManifestBytes = 1024 * 1024;

    /// <summary>The manifest of the artifact, checked: shape, SemVer, the protocol window of the
    /// running backend, sorted capabilities, archive names and platforms, and the commit of the run
    /// that published it.</summary>
    public static async Task<AgentReleaseManifestDto> ReadManifestAsync(
        Stream artifact, string publishedCommit, CancellationToken ct)
    {
        var manifest = await ReadRawManifestAsync(artifact, ct).ConfigureAwait(false);

        Validate(manifest);
        if (!string.Equals(manifest.Commit, publishedCommit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"The agent release manifest names commit {manifest.Commit}, its pipeline run built {publishedCommit}.");
        return manifest;
    }

    /// <summary>The manifest of the artifact exactly as published, bounded and parsed but NOT validated: neither
    /// its protocol window, its commit, its archives nor its signature are looked at. Only the version counter
    /// (<see cref="PublishedAgentReleaseCounter"/>) reads it this way; an adoption always goes through
    /// <see cref="ReadManifestAsync"/>.</summary>
    internal static async Task<AgentReleaseManifestDto> ReadRawManifestAsync(Stream artifact, CancellationToken ct)
    {
        using var zip = new ZipArchive(artifact, ZipArchiveMode.Read, leaveOpen: false);
        var entry = Find(zip, Folder + ManifestName)
            ?? throw new InvalidDataException($"The artifact holds no {Folder}{ManifestName}.");
        if (entry.Length > MaxManifestBytes)
            throw new InvalidDataException("The agent release manifest is too large.");

        // The entry header is only a claim: the bytes actually inflated are what is bounded.
        using var bounded = new MemoryStream();
        await using (var stream = await entry.OpenAsync(ct).ConfigureAwait(false))
            await CopyBoundedAsync(stream, bounded, MaxManifestBytes, ct).ConfigureAwait(false);
        bounded.Position = 0;
        var manifest = await JsonSerializer.DeserializeAsync<AgentReleaseManifestDto>(
                bounded, new JsonSerializerOptions(JsonSerializerDefaults.Web), ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("The agent release manifest is empty.");
        return manifest;
    }

    /// <summary>Unpacks the archives <paramref name="manifest"/> declares into
    /// <paramref name="directory"/>, each one checked for its declared size and SHA-256 and, when it carries
    /// one, for its signature (ADR-063, R-20). Nothing is left behind when a check fails.
    /// <para>The directory belongs to this one call: the caller picks a name nothing else uses and serves it only
    /// once this returns, so it is written in place. It used to be a staging directory renamed at the end, and
    /// Windows refuses to rename a directory while any process (an antivirus, an indexer) reads a file in it: a
    /// valid release was then skipped until the next refresh (2026-12-29).</para></summary>
    public static async Task ExtractAsync(
        Stream artifact, AgentReleaseManifestDto manifest, string directory, AgentReleaseTrust trust, CancellationToken ct)
    {
        VerifyScannerManifest(manifest, trust);
        Directory.CreateDirectory(directory);
        var complete = false;
        try
        {
            using (var zip = new ZipArchive(artifact, ZipArchiveMode.Read, leaveOpen: false))
            {
                foreach (var archive in manifest.Archives)
                {
                    await using var target = new FileStream(
                        Path.Combine(directory, archive.FileName), FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                    await CopyArchiveAsync(zip, manifest, archive, target, trust, ct).ConfigureAwait(false);
                }
            }

            complete = true;
        }
        finally
        {
            if (!complete)
                Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Makes every check <see cref="ExtractAsync"/> makes on the archives
    /// <paramref name="manifest"/> declares (present, declared size, SHA-256, signature when present), writing nothing.</summary>
    public static async Task VerifyArchivesAsync(
        Stream artifact, AgentReleaseManifestDto manifest, AgentReleaseTrust trust, CancellationToken ct)
    {
        VerifyScannerManifest(manifest, trust);
        using var zip = new ZipArchive(artifact, ZipArchiveMode.Read, leaveOpen: false);
        foreach (var archive in manifest.Archives)
            await CopyArchiveAsync(zip, manifest, archive, Stream.Null, trust, ct).ConfigureAwait(false);
    }

    /// <summary>ADR-062, amendment of 2026-12-16: a scanner manifest digest that carries a signature must verify, bound to
    /// the release's version and commit, exactly like an archive signature (ADR-063): a digest changed after signing, or
    /// a signature moved from another release, is tampering and the release is refused. A digest with no signature is not
    /// refused (a pre-amendment signer, or R-20): <see cref="AgentReleaseScannerManifest"/> then treats it as unknown
    /// unless the whole release is unsigned.</summary>
    internal static void VerifyScannerManifest(AgentReleaseManifestDto manifest, AgentReleaseTrust trust)
    {
        if (manifest.ScannerManifestSignature is not { } signature)
            return;
        if (manifest.ScannerManifestSha256 is not { Length: > 0 } sha)
            throw new InvalidDataException("The agent release manifest signs a scanner manifest digest it does not declare.");
        if (trust.VerifyScannerManifest(manifest.SoftwareVersion, manifest.Commit, sha, signature) is { } refusal)
            throw new InvalidDataException(
                $"The scanner manifest digest of agent release {manifest.SoftwareVersion} is not signed by a trusted key: {refusal}.");
    }

    private static async Task CopyArchiveAsync(
        ZipArchive zip, AgentReleaseManifestDto manifest, AgentReleaseArchiveDto archive, Stream target,
        AgentReleaseTrust trust, CancellationToken ct)
    {
        var entry = Find(zip, Folder + archive.FileName)
            ?? throw new InvalidDataException($"Agent release archive is missing: {archive.FileName}");
        if (entry.Length != archive.SizeBytes)
            throw new InvalidDataException(
                $"Agent release archive size mismatch for {archive.FileName}: expected {archive.SizeBytes}, got {entry.Length}");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long written = 0;
        await using (var source = await entry.OpenAsync(ct).ConfigureAwait(false))
        {
            int read;
            while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                // The declared size bounds the copy, whatever the entry header claims.
                written += read;
                if (written > archive.SizeBytes)
                    throw new InvalidDataException($"Agent release archive {archive.FileName} is larger than declared.");
                hash.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
        }

        if (written != archive.SizeBytes)
            throw new InvalidDataException(
                $"Agent release archive size mismatch for {archive.FileName}: expected {archive.SizeBytes}, got {written}");
        var actual = Convert.ToHexStringLower(hash.GetHashAndReset());
        if (!string.Equals(actual, archive.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"Agent release archive SHA-256 mismatch for {archive.FileName}: expected {archive.Sha256}, got {actual}");

        // ADR-063: verified over the size and SHA-256 measured just now on the bytes that are kept, so a signature
        // made for other bytes, another version or another commit is refused: that is tampering. An archive with no
        // signature at all is accepted since R-20 (2026-11-19, a safety check removed on purpose so that an agent can
        // still be deployed when the signing chain fails): its size and SHA-256 were checked above, and the release is
        // marked unsigned (AgentReleaseSignatureState) wherever it is offered.
        if (archive.Signature is not null
            && trust.Verify(manifest.SoftwareVersion, manifest.Commit, archive, written, actual) is { } refusal)
            throw new InvalidDataException($"Agent release archive {archive.FileName} is not signed by a trusted key: {refusal}.");
    }

    /// <summary>Copies the stored artifact into <paramref name="target"/> and fails unless it is exactly
    /// the <paramref name="sizeBytes"/> bytes with the <paramref name="sha256"/> the artifact store
    /// recorded when the run published it: a file replaced or damaged since is not that release.</summary>
    internal static async Task CopyVerifiedAsync(
        Stream source, Stream target, string sha256, long sizeBytes, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > sizeBytes)
                throw new InvalidDataException($"The stored artifact is larger than the {sizeBytes} bytes recorded for it.");
            hash.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }

        if (total != sizeBytes)
            throw new InvalidDataException($"The stored artifact holds {total} bytes, {sizeBytes} were recorded for it.");
        var actual = Convert.ToHexStringLower(hash.GetHashAndReset());
        if (!string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The stored artifact SHA-256 is {actual}, {sha256} was recorded for it.");
    }

    /// <summary>Copies <paramref name="source"/> into <paramref name="target"/>, refusing more than
    /// <paramref name="maxBytes"/> whatever the source claims about its own length.</summary>
    internal static async Task CopyBoundedAsync(Stream source, Stream target, long maxBytes, CancellationToken ct)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException("The agent release manifest is too large.");
            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
    }

    /// <summary>The checks the startup validation of the baked-in release made, plus unique archive
    /// file names (two archives unpacked under one name would overwrite or collide).</summary>
    internal static void Validate(AgentReleaseManifestDto manifest)
    {
        Validator.ValidateObject(manifest, new ValidationContext(manifest), validateAllProperties: true);
        if (!NuGetVersion.TryParse(manifest.SoftwareVersion, out _)
            || Path.GetFileName(manifest.SoftwareVersion) != manifest.SoftwareVersion)
        {
            throw new InvalidDataException(
                $"Agent release softwareVersion is not valid SemVer: {manifest.SoftwareVersion}");
        }

        // Compatibility is protocol and capabilities, never an equal version (ADR-033): a release is
        // offered only when its protocol window includes the protocol of this backend.
        if (manifest.ProtocolVersion != AgentProtocol.CurrentVersion
            || manifest.MinimumSupportedProtocol > AgentProtocol.CurrentVersion
            || manifest.MaximumSupportedProtocol < AgentProtocol.CurrentVersion)
        {
            throw new InvalidDataException("Agent release protocol window does not include the running backend.");
        }

        var capabilities = manifest.SoftwareCapabilities;
        if (capabilities.Count != capabilities.Distinct(StringComparer.Ordinal).Count()
            || !capabilities.SequenceEqual(capabilities.Order(StringComparer.Ordinal), StringComparer.Ordinal))
        {
            throw new InvalidDataException("Agent release capabilities must be sorted and unique.");
        }

        // ValidateObject does not recurse: a scanner manifest signature with null fields is a defect, never a null that
        // reaches the verifier; a signature over a digest the manifest does not declare is one too.
        if (manifest.ScannerManifestSignature is { } scannerSignature)
        {
            Validator.ValidateObject(scannerSignature, new ValidationContext(scannerSignature), validateAllProperties: true);
            if (string.IsNullOrEmpty(manifest.ScannerManifestSha256))
                throw new InvalidDataException("The agent release manifest signs a scanner manifest digest it does not declare.");
        }

        ValidateArchives(manifest);
    }

    /// <summary>At least one archive, one per platform and architecture, unique file names, and each
    /// one a plain file name of a supported platform and architecture.</summary>
    private static void ValidateArchives(AgentReleaseManifestDto manifest)
    {
        if (manifest.Archives.Count == 0)
            throw new InvalidDataException("Agent release manifest contains no archives.");
        if (manifest.Archives.Select(a => (a.Platform, a.Architecture)).Distinct().Count()
            != manifest.Archives.Count)
        {
            throw new InvalidDataException("Agent release manifest contains duplicate platform/architecture entries.");
        }
        // Case-insensitive: the cache directory may live on a case-insensitive file system.
        if (manifest.Archives.Select(a => a.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count()
            != manifest.Archives.Count)
        {
            throw new InvalidDataException("Agent release manifest contains duplicate archive file names.");
        }

        foreach (var archive in manifest.Archives)
        {
            Validator.ValidateObject(archive, new ValidationContext(archive), validateAllProperties: true);
            // ValidateObject does not recurse into a nested object: a signature whose fields are JSON null is a
            // defect of this release (refused, the others still considered), never a null reaching the verifier.
            if (archive.Signature is { } signature)
                Validator.ValidateObject(signature, new ValidationContext(signature), validateAllProperties: true);
            if (Path.GetFileName(archive.FileName) != archive.FileName || archive.FileName is "." or "..")
                throw new InvalidDataException($"Agent archive fileName must not contain a path: {archive.FileName}");
            if (archive.Platform is not ("linux" or "windows"))
                throw new InvalidDataException($"Unsupported agent archive platform: {archive.Platform}");
            if (archive.Architecture is not ("x64" or "arm64"))
                throw new InvalidDataException($"Unsupported agent archive architecture: {archive.Architecture}");
        }
    }

    // An archive written on Windows separates with backslashes; the pipeline runs on Linux, but the
    // name is compared in one form either way.
    private static ZipArchiveEntry? Find(ZipArchive zip, string name) =>
        zip.Entries.FirstOrDefault(entry =>
            string.Equals(entry.FullName.Replace('\\', '/'), name, StringComparison.Ordinal));
}
