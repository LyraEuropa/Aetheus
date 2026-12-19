// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;
using Aetheus.Back.Components.VulnerabilityWatch.VersionComparison;

namespace Aetheus.Back.Components.Analysis.DependencyBump;

/// <summary>
/// The bump of a NuGet package. The version is written either in the project file (<c>Version</c> on a
/// <c>PackageReference</c>) or, with central package management, in the nearest <c>Directory.Packages.props</c>
/// (<c>PackageVersion</c>); every declaration of the package at exactly the current version is changed, and no other. A version
/// that is a property, a floating or a range is not touched. <c>packages.lock.json</c> holds resolved versions and content hashes
/// that only <c>dotnet restore</c> writes, so it is named with that command and never edited. A package no file declares at the current
/// version comes in through another package: it is pinned at the target instead (<see cref="NuGetTransitivePin"/>, O-23).
/// </summary>
internal static partial class NuGetBump
{
    private const string Ecosystem = "NuGet";

    public static DependencyBumpResult Plan(DependencyBumpRequest request, RepositoryFiles files)
    {
        var sourceName = RepositoryFiles.NameOf(request.SourcePath);
        var directory = RepositoryFiles.DirectoryOf(request.SourcePath);
        var sourceIsLock = sourceName.Equals(NuGetProjectFiles.LockName, StringComparison.OrdinalIgnoreCase);
        if (!sourceIsLock && !NuGetProjectFiles.IsMsBuildFile(sourceName))
            return DependencyBumpResult.Refused(DependencyBumpRefusal.ManifestNotFound,
                $"The NuGet bump reads {NuGetProjectFiles.LockName}, project files and MSBuild .props or .targets files, not '{request.SourcePath}'.");

        var candidates = Candidates(request, files, sourceIsLock, directory);
        if (candidates.Count == 0)
            return DependencyBumpResult.Refused(DependencyBumpRefusal.ManifestNotFound, $"No project file or MSBuild file was given for '{directory}'.");

        var skipped = new List<string>();
        var edits = new List<DependencyBumpFileEdit>();
        foreach (var path in candidates)
        {
            var versions = MsBuildDocument.ReadVersions(files.Read(path)!, request.PackageName);
            if (versions is null)
                return DependencyBumpResult.Refused(DependencyBumpRefusal.UnreadableManifest, $"'{path}' is not an XML document.");
            var toChange = new List<MsBuildVersion>();
            foreach (var version in versions) Classify(request, path, version, toChange, skipped);
            if (toChange.Count == 0) continue;
            var changed = MsBuildDocument.Replace(files.Read(path)!, toChange, request.TargetVersion, out var error);
            if (changed is null)
                return DependencyBumpResult.Refused(DependencyBumpRefusal.EditNotVerified, $"The edit of '{path}' was refused: {error}");
            edits.Add(new DependencyBumpFileEdit(path, changed,
                [.. toChange.Select(version => new DependencyBumpChange($"{version.ElementName} {request.PackageName} {request.CurrentVersion} -> {request.TargetVersion}", version.Line))]));
        }

        if (edits.Count == 0)
        {
            if (skipped.Count > 0) return DependencyBumpResult.Refused(DependencyBumpRefusal.VersionNotPinned, string.Join(" ", skipped));
            // O-23: no file declares it at the vulnerable version, so it comes in through another package: it is pinned at the fix instead.
            if (!Pinned().IsMatch(request.TargetVersion))
                return DependencyBumpResult.Refused(DependencyBumpRefusal.InvalidRequest, $"'{request.TargetVersion}' is not one NuGet version a pin can write.");
            return NuGetTransitivePin.Plan(request, files, directory, candidates);
        }

        var locks = NuGetProjectFiles.LocksToRefresh([request.PackageName], files, edits);
        if (sourceIsLock && !locks.Exists(refresh => refresh.LockFile == request.SourcePath))
            locks.Add(new DependencyBumpLockRefresh(request.SourcePath, RepositoryFiles.DirectoryOf(request.SourcePath), NuGetProjectFiles.RestoreCommand));
        return DependencyBumpResult.Done(edits, [.. locks.OrderBy(refresh => refresh.LockFile, StringComparer.Ordinal)]);
    }

    private static List<string> Candidates(DependencyBumpRequest request, RepositoryFiles files, bool sourceIsLock, string directory)
    {
        var paths = new List<string>();
        if (sourceIsLock) paths.AddRange(files.InDirectory(directory).Where(path => NuGetProjectFiles.IsProjectFile(RepositoryFiles.NameOf(path))));
        else if (files.Contains(request.SourcePath)) paths.Add(request.SourcePath);
        if (files.NearestUp(directory, "Directory.Packages.props") is { } central) paths.Add(central);
        foreach (var ancestor in RepositoryFiles.AncestorsOrSelf(directory))
        {
            foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets" })
                if (files.Find(ancestor, name) is { } found) paths.Add(found);
        }

        return [.. paths.Distinct(StringComparer.Ordinal)];
    }

    private static void Classify(
        DependencyBumpRequest request, string path, MsBuildVersion version, List<MsBuildVersion> toChange, List<string> skipped)
    {
        // A declaration at another version is left here: the transitive pin (O-23) raises it when it is the central one, or refuses with it.
        if (version.Value is null)
        {
            skipped.Add($"'{path}' line {version.Line} writes the {version.Holder} of {request.PackageName} in a form a bump does not edit in place (an entity, a CDATA section or markup).");
        }
        else if (!Pinned().IsMatch(version.Value))
        {
            skipped.Add($"'{path}' line {version.Line} gives {request.PackageName} the version '{version.Value}', which is a property, a floating version or a range, not one version: a bump does not choose what it stands for.");
        }
        else if (VersionComparators.Compare(Ecosystem, version.Value, request.CurrentVersion) == VersionOrder.Equal)
        {
            toChange.Add(version);
        }
    }

    [GeneratedRegex(@"^\d+(\.\d+){0,3}(-[0-9A-Za-z.\-]+)?(\+[0-9A-Za-z.\-]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pinned();
}
