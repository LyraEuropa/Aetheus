// SPDX-License-Identifier: EUPL-1.2
using System.Text;

namespace Aetheus.Back.Components.Inventory;

internal sealed record ManifestFile(string Path, string BlobId, ManifestKind Kind)
{
    public string Directory => Path.Contains('/', StringComparison.Ordinal) ? Path[..Path.LastIndexOf('/')] : string.Empty;

    public string Technology => ManifestCatalog.Technology(Kind);
}

/// <summary>
/// What the manifests of one revision state together. A lock file decides for the project that uses it (<see cref="NuGetLockFiles"/>
/// for .NET): the project file adds nothing, and a project file with no lock file is what makes the read partial.
/// </summary>
internal sealed class ManifestCollector
{
    private static readonly ManifestKind[] JavaScriptLocks = [ManifestKind.NpmLock, ManifestKind.PnpmLock, ManifestKind.YarnLock];
    private static readonly ManifestKind[] PythonLocks = [ManifestKind.PoetryLock, ManifestKind.UvLock];
    private const string LockFilePathProperty = "NuGetLockFilePath";

    private readonly Dictionary<ManifestKind, Action<ManifestFile, byte[]>> _readers;
    private readonly IReadOnlyList<ManifestFile> _manifests;
    private readonly List<(string Directory, IReadOnlyDictionary<string, string> Versions)> _central = [];
    private readonly List<(ManifestFile File, IReadOnlyList<(string Name, string Version)> Pins)> _transitivePins = [];
    private readonly NuGetLockFiles _nugetLocks;

    public ManifestCollector(IReadOnlyList<ManifestFile> manifests)
    {
        _manifests = manifests;
        _nugetLocks = new NuGetLockFiles(manifests);
        _readers = new Dictionary<ManifestKind, Action<ManifestFile, byte[]>>
        {
            [ManifestKind.PackagesLock] = ReadNuGetLock,
            [ManifestKind.CentralPackages] = ReadCentralPackages,
            [ManifestKind.DotnetProject] = ReadDotnetProject,
            [ManifestKind.GlobalJson] = (file, bytes) => AddOne(file, DotnetManifestParser.ParseGlobalJson(bytes)),
            [ManifestKind.NpmLock] = (file, bytes) => Add(file, NodeManifestParser.ParseNpmLock(bytes)),
            [ManifestKind.PnpmLock] = (file, bytes) => Add(file, NodeManifestParser.ParsePnpmLock(Text(bytes))),
            [ManifestKind.YarnLock] = (file, bytes) => Add(file, NodeManifestParser.ParseYarnLock(Text(bytes))),
            [ManifestKind.PackageJson] = ReadPackageJson,
            [ManifestKind.Nvmrc] = (file, bytes) => AddOne(file, NodeManifestParser.ParseNvmrc(Text(bytes))),
            [ManifestKind.ComposerLock] = (file, bytes) => Add(file, PhpManifestParser.ParseLock(bytes)),
            [ManifestKind.ComposerJson] = ReadComposerJson,
            [ManifestKind.PythonRequirements] = ReadRequirements,
            [ManifestKind.PoetryLock] = (file, bytes) => Add(file, TextManifestParser.ParseTomlLock(Text(bytes), InventoryEcosystems.PyPI)),
            [ManifestKind.UvLock] = (file, bytes) => Add(file, TextManifestParser.ParseTomlLock(Text(bytes), InventoryEcosystems.PyPI)),
            [ManifestKind.CargoLock] = (file, bytes) => Add(file, TextManifestParser.ParseTomlLock(Text(bytes), InventoryEcosystems.Crates)),
            [ManifestKind.RubyLock] = (file, bytes) => Add(file, TextManifestParser.ParseGemfileLock(Text(bytes))),
            [ManifestKind.MavenPom] = ReadPom,
            [ManifestKind.GoMod] = ReadGoMod,
            [ManifestKind.Dockerfile] = ReadDockerfile,
            [ManifestKind.MsBuildImport] = (file, bytes) => CheckImports(file, Text(bytes)),
            [ManifestKind.Solution] = (file, bytes) => RecordIf(!SolutionFiles.StayInRepository(file.Path, Text(bytes)), InventoryGapCodes.MsBuildFileNotRead, file)
        };
    }

    public List<InventoryEntry> Entries { get; } = [];

    public List<InventoryGap> Gaps { get; } = [];

    public HashSet<string> DirectNames { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The files to open, central versions first: a project file needs them. A technology that is
    /// recognized but has no reader is recorded at once. Every MSBuild file is opened, beside a lock file too, for what it imports
    /// (<see cref="CheckImports"/>).</summary>
    public IReadOnlyList<ManifestFile> Plan()
    {
        var plan = new List<ManifestFile>();
        foreach (var manifest in _manifests)
        {
            if (manifest.Kind == ManifestKind.Gradle
                || (manifest.Kind == ManifestKind.PythonProject && !HasLock(manifest, PythonLocks)))
                Gaps.Add(new InventoryGap(InventoryGapCodes.NotRead, manifest.Technology));
            else if (manifest.Kind == ManifestKind.MsBuildOpaque)
                Gaps.Add(new InventoryGap(InventoryGapCodes.MsBuildFileNotRead, manifest.Technology));
            else if (manifest.Kind == ManifestKind.LinkedContent)
                Gaps.Add(new InventoryGap(InventoryGapCodes.LinkedContentNotRead)); // of no technology: it may hold any.
            else if (_readers.ContainsKey(manifest.Kind))
                plan.Add(manifest);
        }

        // The imported MSBuild files last: they state no package, so a file limit leaves them out first (and says so).
        return [.. plan.OrderBy(manifest => manifest.Kind switch { ManifestKind.CentralPackages => 0, ManifestKind.MsBuildImport => 2, _ => 1 })
            .ThenBy(manifest => manifest.Path, StringComparer.Ordinal)];
    }

    /// <summary>Whether a project restored without a lock file takes its versions from this central file: only then are its versions and
    /// pins inventoried (a lock file states what its project restores).</summary>
    private bool ServesProjectWithoutLock(ManifestFile central) =>
        _manifests.Any(other => other.Kind == ManifestKind.DotnetProject
                                && Covers(central.Directory, other.Directory) && !_nugetLocks.HasLock(other));

    /// <summary>A lock file states what NuGet restored for the project that uses it; one that no project uses is read all the same (the
    /// watch sees its versions) and is a gap: it may state what no build restores.</summary>
    private void ReadNuGetLock(ManifestFile file, byte[] bytes)
    {
        Add(file, DotnetManifestParser.ParseLock(bytes));
        RecordIf(!_nugetLocks.IsUsed(file), InventoryGapCodes.LockFileNotUsed, file);
        RecordIf(DotnetManifestParser.IsIncompleteLock(bytes), InventoryGapCodes.IncompleteLockFile, file);
    }

    public void Read(ManifestFile file, byte[] content) => _readers[file.Kind](file, content);

    private void Add(ManifestFile file, IEnumerable<InventoryEntry> entries) =>
        Entries.AddRange(entries.Select(entry => entry with { SourcePath = file.Path }));

    private void AddOne(ManifestFile file, InventoryEntry? entry)
    {
        if (entry is not null) Add(file, [entry]);
    }

    private void ReadCentralPackages(ManifestFile file, byte[] bytes)
    {
        var xml = Text(bytes);
        CheckImports(file, xml);
        if (!ServesProjectWithoutLock(file)) return;
        RecordCount(DotnetManifestParser.UnresolvedNames(xml, DotnetManifestParser.CentralVersionItem), InventoryGapCodes.UnresolvedPackageName, file);
        _central.Add((file.Directory, DotnetManifestParser.ParseCentralVersions(xml)));
        if (DotnetManifestParser.TransitivePinningEnabled(xml)) _transitivePins.Add((file, DotnetManifestParser.ParseTransitivePins(xml)));
    }

    /// <summary>
    /// Call once every file is read. With <c>CentralPackageTransitivePinningEnabled</c>, a <c>PackageVersion</c> is also the pin of a package
    /// that only comes in through another one (R14-2): it may decide the version that is restored there, so it is inventoried (not direct,
    /// sourced from its <c>Directory.Packages.props</c>), where it used to be absent, hence invisible to the watch and to the automatic update.
    /// Every pin of every file is inventoried: MSBuild only imports the nearest <c>Directory.Packages.props</c>, so a nested one pins its own
    /// folder at its own version; two items of one version merge into one when the inventory is built. A pin states what a file names, never
    /// what a project restores: it proves nothing (decision 2026-12-14, only lock files do).
    /// </summary>
    public void CompleteTransitivePins()
    {
        foreach (var (file, pins) in _transitivePins)
        {
            foreach (var (name, version) in pins)
                Entries.Add(new InventoryEntry(InventoryEcosystems.NuGet, name, version, IsDirect: false, SourcePath: file.Path));
        }
    }

    /// <summary>A project file beside its lock file is read for its imports only: the lock file states what it restores. Without one, every
    /// project is a gap (decision 2026-12-14: what a project restores is stated by its own lock file or not at all), and its references
    /// are inventoried as the file names them.</summary>
    private void ReadDotnetProject(ManifestFile file, byte[] bytes)
    {
        var xml = Text(bytes);
        CheckImports(file, xml);
        if (_nugetLocks.HasLock(file)) return;
        var central = _central
            .Where(props => Covers(props.Directory, file.Directory))
            .OrderByDescending(props => props.Directory.Length)
            .Select(props => props.Versions)
            .FirstOrDefault() ?? new Dictionary<string, string>();
        var (entries, unresolved) = DotnetManifestParser.ParseProject(xml, central);
        Add(file, entries);
        Gaps.Add(new InventoryGap(InventoryGapCodes.NoLockFile, file.Technology));
        RecordCount(unresolved, InventoryGapCodes.Unpinned, file);
        RecordCount(DotnetManifestParser.UnresolvedNames(xml, DotnetManifestParser.ReferenceItem), InventoryGapCodes.UnresolvedPackageName, file);
    }

    /// <summary>R14-2 fifth verification: an MSBuild file that imports what the repository does not hold (an absolute, computed or outside
    /// path, see <see cref="MsBuildImports"/>) is a gap of .NET: the imported file is not read. Seventh verification: one that names
    /// <c>NuGetLockFilePath</c> anywhere (a property, an attribute, a task's <c>Properties</c>, any case) moves the lock file NuGet uses, so
    /// a lock file of the usual name may be stale: a gap of .NET too. r14c: one with a <c>PackageDownload</c> downloads a package no lock
    /// file states: a gap of .NET as well.</summary>
    private void CheckImports(ManifestFile file, string xml)
    {
        RecordIf(!MsBuildImports.StayInRepository(file.Path, xml, IsRepositoryFile), InventoryGapCodes.MsBuildFileNotRead, file);
        RecordIf(xml.Contains(LockFilePathProperty, StringComparison.OrdinalIgnoreCase), InventoryGapCodes.LockFilePathSet, file);
        RecordIf(DotnetManifestParser.DownloadsPackages(xml), InventoryGapCodes.PackageDownloadNotLocked, file);
    }

    private void RecordIf(bool condition, string code, ManifestFile file)
    {
        if (condition) Gaps.Add(new InventoryGap(code, file.Technology));
    }

    private bool IsRepositoryFile(string path) => _manifests.Any(manifest => string.Equals(manifest.Path, path, StringComparison.Ordinal));

    private void ReadPackageJson(ManifestFile file, byte[] bytes)
    {
        var (direct, runtime) = NodeManifestParser.ParsePackageJson(bytes);
        DirectNames.UnionWith(direct);
        AddOne(file, runtime);
        // A workspace member shares the lock file of the repository root.
        if (direct.Count > 0 && !HasLockAbove(file, JavaScriptLocks))
            Gaps.Add(new InventoryGap(InventoryGapCodes.NoLockFile, file.Technology));
    }

    private void ReadComposerJson(ManifestFile file, byte[] bytes)
    {
        var (entries, direct, unpinned) = PhpManifestParser.ParseProject(bytes);
        DirectNames.UnionWith(direct);
        if (HasLock(file, [ManifestKind.ComposerLock]))
        {
            Add(file, entries.Where(entry => entry.Kind == ProjectInventoryItemKind.Runtime));
            return;
        }

        Add(file, entries);
        if (direct.Count > 0) Gaps.Add(new InventoryGap(InventoryGapCodes.NoLockFile, file.Technology));
        RecordCount(unpinned, InventoryGapCodes.Unpinned, file);
    }

    private void ReadRequirements(ManifestFile file, byte[] bytes)
    {
        var (entries, unpinned) = TextManifestParser.ParseRequirements(Text(bytes));
        Add(file, entries);
        if (HasLock(file, PythonLocks)) return;
        Gaps.Add(new InventoryGap(InventoryGapCodes.NoLockFile, file.Technology));
        RecordCount(unpinned, InventoryGapCodes.Unpinned, file);
    }

    private void ReadPom(ManifestFile file, byte[] bytes)
    {
        var (entries, unresolved) = TextManifestParser.ParsePom(Text(bytes));
        Add(file, entries);
        Gaps.Add(new InventoryGap(InventoryGapCodes.NoLockFile, file.Technology));
        RecordCount(unresolved, InventoryGapCodes.Unpinned, file);
    }

    private void ReadGoMod(ManifestFile file, byte[] bytes)
    {
        var (entries, complete) = TextManifestParser.ParseGoMod(Text(bytes));
        Add(file, entries);
        if (!complete) Gaps.Add(new InventoryGap(InventoryGapCodes.NoLockFile, file.Technology));
    }

    private void ReadDockerfile(ManifestFile file, byte[] bytes)
    {
        var (entries, unresolved) = DockerfileParser.Parse(Text(bytes));
        Add(file, entries);
        RecordCount(unresolved, InventoryGapCodes.UnresolvedImage, file);
    }

    private void RecordCount(int count, string code, ManifestFile file)
    {
        for (var index = 0; index < count; index++) Gaps.Add(new InventoryGap(code, file.Technology));
    }

    private bool HasLock(ManifestFile file, IReadOnlyCollection<ManifestKind> kinds) =>
        _manifests.Any(other => kinds.Contains(other.Kind) && other.Directory == file.Directory);

    private bool HasLockAbove(ManifestFile file, IReadOnlyCollection<ManifestKind> kinds) =>
        _manifests.Any(other => kinds.Contains(other.Kind) && Covers(other.Directory, file.Directory));

    /// <summary>Whether a file of <paramref name="ancestor"/> applies to <paramref name="directory"/>, itself included.</summary>
    private static bool Covers(string ancestor, string directory) =>
        ancestor.Length == 0 || directory == ancestor || directory.StartsWith(ancestor + "/", StringComparison.Ordinal);

    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);
}
