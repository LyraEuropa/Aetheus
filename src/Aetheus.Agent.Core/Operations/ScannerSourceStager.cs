// SPDX-License-Identifier: EUPL-1.2
using System.Runtime.InteropServices;

namespace Aetheus.Agent.Core.Operations;

/// <summary>
/// Projects scanner input into the agent-owned, Docker-visible work directory when systemd
/// <c>PrivateTmp</c> hides the pipeline workspace from the Docker daemon.
/// </summary>
internal static class ScannerSourceStager
{
    private const int MaxStagedSourceEntries = 200_000;
    private const long MaxStagedSourceBytes = 20L * 1024 * 1024 * 1024;

    // SafeDirectories satisfies CA5392. On Linux the loader only reads the AssemblyDirectory flag, which this
    // value leaves out: libc is no longer looked for in the application directory first and still resolves
    // through the system loader as before (the published agent ships no libc of its own).
    // CA2101 asks for an explicit string marshaling: given here rather than suppressed, because a
    // path is exactly the kind of argument where an implicit ANSI conversion silently mangles
    // non-ASCII characters, and this one names a file the scanner then reads.
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", SetLastError = true, EntryPoint = "link",
        CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int CreateHardLinkUnix(string existingPath, string newPath);

    internal static void StageSourceTree(
        string sourceDirectory,
        string destinationDirectory,
        ILogger logger,
        bool useHardLinks = true,
        bool includeNodeModules = false)
    {
        var sourceRoot = Path.GetFullPath(sourceDirectory);
        var destinationRoot = Path.GetFullPath(destinationDirectory);
        if (!Directory.Exists(sourceRoot))
            throw new DirectoryNotFoundException($"Scanner source directory does not exist: {sourceRoot}");
        if (IsPathWithin(destinationRoot, sourceRoot) || IsPathWithin(sourceRoot, destinationRoot))
            throw new IOException("Scanner source staging directories must not overlap.");

        Directory.CreateDirectory(destinationRoot);
        ScannerFileSecurity.TrySetOwnerOnly(destinationRoot, logger);
        var pending = new Stack<(string Source, string Destination)>();
        pending.Push((sourceRoot, destinationRoot));
        var entryCount = 0;
        long totalBytes = 0;
        var enumeration = new EnumerationOptions
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false
        };

        while (pending.Count > 0)
        {
            var (currentSource, currentDestination) = pending.Pop();
            foreach (var entry in new DirectoryInfo(currentSource).EnumerateFileSystemInfos("*", enumeration))
            {
                if (++entryCount > MaxStagedSourceEntries)
                    throw new IOException($"Scanner source exceeds the {MaxStagedSourceEntries} entry staging limit.");

                var relative = Path.GetRelativePath(sourceRoot, entry.FullName);
                if (ShouldExcludeFromProjection(relative, includeNodeModules))
                    continue;
                var destination = Path.GetFullPath(Path.Combine(destinationRoot, relative));
                if (!IsPathWithin(destination, destinationRoot))
                    throw new IOException($"Scanner source entry escapes the staging directory: {relative}");

                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    StageSafeSymbolicLink(entry, destination, sourceRoot);
                    continue;
                }

                if ((entry.Attributes & FileAttributes.Directory) != 0)
                {
                    Directory.CreateDirectory(destination);
                    pending.Push((entry.FullName, destination));
                    continue;
                }

                var file = (FileInfo)entry;
                totalBytes = checked(totalBytes + file.Length);
                if (totalBytes > MaxStagedSourceBytes)
                    throw new IOException($"Scanner source exceeds the {MaxStagedSourceBytes} byte staging limit.");
                StageFile(file.FullName, destination, useHardLinks);
            }
        }
    }

    internal static bool ShouldExcludeFromProjection(
        string relativePath,
        bool includeNodeModules = false)
    {
        var segments = relativePath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        var isInstalledPackage = segments.Any(segment =>
            segment.Equals("node_modules", StringComparison.OrdinalIgnoreCase));
        if (isInstalledPackage)
            return !includeNodeModules;

        return segments.Any(segment =>
            segment.Equals(".pipeline-artifacts", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("bin", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("obj", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("coverage", StringComparison.OrdinalIgnoreCase));
    }

    private static void StageSafeSymbolicLink(
        FileSystemInfo sourceLink,
        string destination,
        string sourceRoot)
    {
        var linkTarget = SafeLinkTarget(sourceLink.FullName, sourceLink.LinkTarget, sourceRoot);
        if ((sourceLink.Attributes & FileAttributes.Directory) != 0)
            Directory.CreateSymbolicLink(destination, linkTarget);
        else
            File.CreateSymbolicLink(destination, linkTarget);
    }

    /// <summary>The target of the symbolic link at <paramref name="linkPath"/>, kept as written, when it is
    /// relative and resolves inside <paramref name="sourceRoot"/>; any other link is refused.</summary>
    internal static string SafeLinkTarget(string linkPath, string? linkTarget, string sourceRoot)
    {
        if (string.IsNullOrWhiteSpace(linkTarget) || Path.IsPathRooted(linkTarget))
            throw new IOException($"Scanner source contains an unsafe symbolic link: {linkPath}");

        var resolvedTarget = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(linkPath) ?? sourceRoot,
            linkTarget));
        if (!IsPathWithin(resolvedTarget, sourceRoot))
            throw new IOException($"Scanner source symbolic link escapes the workspace: {linkPath}");
        return linkTarget;
    }

    private static void StageFile(string source, string destination, bool useHardLinks)
    {
        if (useHardLinks && !OperatingSystem.IsWindows() && CreateHardLinkUnix(source, destination) == 0)
            return;

        if (File.Exists(destination))
            ClearReadOnlyThenDelete(destination);
        File.Copy(source, destination);
        // File.Copy keeps the read-only attribute (on Linux, the missing write permission) git puts on
        // .git/objects/pack/*.idx and *.pack. It is cleared on the copy, on every OS: the copy is its own file
        // (never a hard link to the workspace), the projection is mounted read-only into the scanners anyway,
        // and on Windows a read-only copy could not be deleted when the projection is refreshed or cleaned
        // (aetheus-security run 5194).
        var attributes = File.GetAttributes(destination);
        if ((attributes & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(destination, attributes & ~FileAttributes.ReadOnly);
    }

    /// <summary>Deletes an agent-owned projection tree, read-only files included (a projection staged by an
    /// agent that still copied the attribute). Symbolic links and junctions are removed as links: their
    /// targets are never entered, so nothing outside the tree loses its read-only attribute.</summary>
    internal static void DeleteTree(string directory)
    {
        // A root that is itself a link (symbolic link or junction) is removed as a link: its target is never
        // entered, so nothing outside the tree loses its read-only attribute.
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(directory);
            return;
        }
        // Only Windows refuses to delete a read-only file, so the attribute is cleared there only. Elsewhere
        // the file mode is left alone: a file staged as a hard link shares its inode, and so its mode, with
        // the pipeline workspace.
        if (OperatingSystem.IsWindows())
            ClearReadOnlyAttributes(directory);
        Directory.Delete(directory, recursive: true);
    }

    private static void ClearReadOnlyAttributes(string directory)
    {
        var enumeration = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
            RecurseSubdirectories = true,
            ReturnSpecialDirectories = false
        };
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", enumeration))
        {
            if ((file.Attributes & FileAttributes.ReadOnly) != 0)
                file.Attributes &= ~FileAttributes.ReadOnly;
        }
    }

    private static void ClearReadOnlyThenDelete(string file)
    {
        var attributes = File.GetAttributes(file);
        if (OperatingSystem.IsWindows()
            && (attributes & FileAttributes.ReadOnly) != 0 && (attributes & FileAttributes.ReparsePoint) == 0)
            File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
        File.Delete(file);
    }

    internal static bool IsPathWithin(string path, string root)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var normalizedPath = Path.GetFullPath(path);
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return normalizedPath.Equals(normalizedRoot, comparison)
            || normalizedPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, comparison);
    }
}
