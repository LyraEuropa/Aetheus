// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Analysis.DependencyBump;

/// <summary>
/// The files a NuGet edit reads and the lock files it leaves to <c>dotnet restore</c>: which names are project files or MSBuild imports, and
/// which <c>packages.lock.json</c> describe what an edit changed. Shared by <see cref="NuGetBump"/>, <see cref="NuGetTransitivePin"/>, the
/// .NET servicing alignment and the manual fixes, so none of them depends on another for it.
/// </summary>
internal static class NuGetProjectFiles
{
    public const string LockName = "packages.lock.json";
    public const string RestoreCommand = "dotnet restore --force-evaluate";

    private static readonly string[] ProjectExtensions = [".csproj", ".fsproj", ".vbproj"];

    /// <summary>The lock files that describe the packages of what was edited: next to an edited project, or anywhere below an edited shared file.
    /// Null <paramref name="packageNames"/> takes every lock file in scope, as a moved runtime property changes what a restore resolves.</summary>
    public static List<DependencyBumpLockRefresh> LocksToRefresh(
        IReadOnlyCollection<string>? packageNames, RepositoryFiles files, IEnumerable<DependencyBumpFileEdit> edits)
    {
        var locks = new SortedDictionary<string, DependencyBumpLockRefresh>(StringComparer.Ordinal);
        foreach (var edit in edits)
        {
            var editedDirectory = RepositoryFiles.DirectoryOf(edit.Path);
            var scope = IsProjectFile(RepositoryFiles.NameOf(edit.Path)) ? files.InDirectory(editedDirectory) : files.Under(editedDirectory);
            foreach (var lockPath in scope.Where(path => RepositoryFiles.NameOf(path).Equals(LockName, StringComparison.OrdinalIgnoreCase)))
            {
                var content = files.Read(lockPath)!;
                // A lock file given with its content that never names a package does not change; one given empty is only present.
                if (packageNames is not null && content.Length > 0 && !packageNames.Any(name => content.Contains(name, StringComparison.OrdinalIgnoreCase))) continue;
                locks[lockPath] = new DependencyBumpLockRefresh(lockPath, RepositoryFiles.DirectoryOf(lockPath), RestoreCommand);
            }
        }

        return [.. locks.Values];
    }

    /// <summary>Whether <paramref name="name"/> is a file whose package declarations a NuGet bump reads: a project or an MSBuild import.</summary>
    public static bool IsMsBuildFile(string name) => IsProjectFile(name) || IsMsBuildImport(name);

    /// <summary>Whether <paramref name="name"/> is a project file (<c>.csproj</c>, <c>.fsproj</c>, <c>.vbproj</c>).</summary>
    public static bool IsProjectFile(string name) => ProjectExtensions.Any(extension => name.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether <paramref name="name"/> is an MSBuild import (<c>.props</c> or <c>.targets</c>).</summary>
    public static bool IsMsBuildImport(string name) =>
        name.EndsWith(".props", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".targets", StringComparison.OrdinalIgnoreCase);
}
