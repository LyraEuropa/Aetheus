// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Operations;
using Microsoft.Extensions.Logging;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// The best-effort cleanups of a backup restore (the extraction directory, the previous copy of a restored source)
/// never replace the outcome being reported, but what they leave on disk is logged with its path: the previous
/// copy still holds the replaced data, and a leftover extraction directory holds a database dump.
/// </summary>
public sealed class BackupCleanupLoggingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aetheus-backup-cleanup-").FullName;
    private readonly RecordingLogger<BackupCleanupLoggingTests> _logger = new();

    public void Dispose() => TestDirectories.Delete(_dir);

    private static Exception Failure(string kind) => kind == "io"
        ? new IOException("The process cannot access the file because it is being used by another process.")
        : new UnauthorizedAccessException("Access to the path is denied.");

    [Theory]
    [InlineData("io")]
    [InlineData("access")]
    public void AnExtractionDirectoryThatCannotBeDeleted_IsLoggedWithItsPath_AndNotThrown(string kind)
    {
        var failure = Failure(kind);
        var extraction = Directory.CreateDirectory(Path.Combine(_dir, "aetheus-backup-x")).FullName;

        BackupArchivePathHelpers.TryDeleteDirectory(extraction, _logger, _ => throw failure);

        var warning = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Same(failure, warning.Exception);
        Assert.Contains(extraction, warning.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(extraction));
    }

    [Fact]
    public void AnExtractionDirectory_IsDeleted_WithoutAnyLog()
    {
        var extraction = Directory.CreateDirectory(Path.Combine(_dir, "aetheus-backup-y", "nested")).Parent!.FullName;

        BackupArchivePathHelpers.TryDeleteDirectory(extraction, _logger);

        Assert.False(Directory.Exists(extraction));
        Assert.Empty(_logger.Entries);
    }

    [Theory]
    [InlineData("io")]
    [InlineData("access")]
    public void APreviousCopyThatCannotBeDeletedAfterTheRestore_IsLoggedWithItsPath_AndNotThrown(string kind)
    {
        var failure = Failure(kind);
        var previous = Path.Combine(_dir, ".aetheus-previous-1");
        File.WriteAllText(previous, "replaced data");

        BackupBundleRestorer.TryDeleteIfExists(previous, directory: false, _logger, (_, _) => throw failure);

        var warning = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Same(failure, warning.Exception);
        Assert.Contains(previous, warning.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(previous));
    }

    [Fact]
    public void APreviousCopy_IsDeleted_WithoutAnyLog()
    {
        var previous = Path.Combine(_dir, ".aetheus-previous-2");
        File.WriteAllText(previous, "replaced data");

        BackupBundleRestorer.TryDeleteIfExists(previous, directory: false, _logger);

        Assert.False(File.Exists(previous));
        Assert.Empty(_logger.Entries);
    }
}
