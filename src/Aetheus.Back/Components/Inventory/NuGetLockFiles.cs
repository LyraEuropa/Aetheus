// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Inventory;

/// <summary>
/// R14-2 sixth verification: which lock file NuGet uses for each .NET project, as NuGet chooses it. Its own
/// <c>packages.&lt;project&gt;.lock.json</c> first (the project name, spaces as <c>_</c>); else <c>packages.lock.json</c>, and only for the
/// single project of its folder (two projects of one folder would share it, so it states neither). Names are matched as written: NuGet on
/// Linux does not find a lock file cased otherwise. A lock file no project uses states what no build restores.
/// </summary>
internal sealed class NuGetLockFiles
{
    private const string SharedLock = "packages.lock.json";

    private readonly HashSet<string> _lockedProjects = new(StringComparer.Ordinal);
    private readonly HashSet<string> _usedLocks = new(StringComparer.Ordinal);

    public NuGetLockFiles(IReadOnlyList<ManifestFile> manifests)
    {
        var locks = manifests.Where(manifest => manifest.Kind == ManifestKind.PackagesLock)
            .Select(manifest => manifest.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var folder in manifests.Where(manifest => manifest.Kind == ManifestKind.DotnetProject).GroupBy(manifest => manifest.Directory, StringComparer.Ordinal))
        {
            var single = folder.Count() == 1;
            foreach (var project in folder)
            {
                var own = InFolder(folder.Key, "packages." + ProjectName(project.Path).Replace(' ', '_') + ".lock.json");
                var shared = InFolder(folder.Key, SharedLock);
                var used = locks.Contains(own) ? own : single && locks.Contains(shared) ? shared : null;
                if (used is null) continue;
                _lockedProjects.Add(project.Path);
                _usedLocks.Add(used);
            }
        }
    }

    /// <summary>Whether NuGet restores the project from a lock file of the repository.</summary>
    public bool HasLock(ManifestFile project) => _lockedProjects.Contains(project.Path);

    /// <summary>Whether a project of the repository restores from this lock file.</summary>
    public bool IsUsed(ManifestFile lockFile) => _usedLocks.Contains(lockFile.Path);

    private static string InFolder(string directory, string name) => directory.Length == 0 ? name : directory + "/" + name;

    private static string ProjectName(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        return name[..name.LastIndexOf('.')];
    }
}
