// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Agent.Core.Operations;

internal sealed class VerifiedBackupBundle(
    string extractionRoot,
    string? databaseDumpPath,
    IReadOnlyList<BackupBundleSource> sources,
    ILogger logger) : IDisposable
{
    internal string ExtractionRoot { get; } = extractionRoot;
    internal string? DatabaseDumpPath { get; } = databaseDumpPath;
    internal IReadOnlyList<BackupBundleSource> Sources { get; } = sources;

    /// <summary>Where the best-effort cleanups of this bundle and of its restore say what they left on disk.</summary>
    internal ILogger Logger { get; } = logger;

    public void Dispose() => BackupArchivePathHelpers.TryDeleteDirectory(ExtractionRoot, Logger);
}
