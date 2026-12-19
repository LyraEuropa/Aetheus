// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.VulnerabilityWatch.VersionComparison;

namespace Aetheus.Back.Components.Analysis.DependencyBump;

/// <summary>
/// O-23: the pin of a NuGet package that no project or MSBuild file declares at the vulnerable version, because it only comes in through
/// another package. With central package management (<c>ManagePackageVersionsCentrally</c> true) the nearest <c>Directory.Packages.props</c>
/// gets a <c>PackageVersion</c> at the fixed version (or its existing one is raised to it) and <c>CentralPackageTransitivePinningEnabled</c>
/// is added when the repository does not set it, since without it a central version only reaches direct references. Without central
/// management, the one project of the lock file's directory gets an explicit <c>PackageReference</c>. Whatever would need a guess (several
/// projects, pinning turned off on purpose, the package declared elsewhere at another version) is refused with the edit to make by hand.
/// The lock files stay for <c>dotnet restore</c>, as for any NuGet bump.
/// </summary>
internal static class NuGetTransitivePin
{
    public const string PinningProperty = "CentralPackageTransitivePinningEnabled";
    private const string CentralProperty = "ManagePackageVersionsCentrally";
    private const string CentralFile = "Directory.Packages.props";
    private const string Ecosystem = "NuGet";

    public static string CentralLine(string package, string version) => $"<PackageVersion Include=\"{package}\" Version=\"{version}\" />";

    public static string ReferenceLine(string package, string version) => $"<PackageReference Include=\"{package}\" Version=\"{version}\" />";

    public static string PinningLine => $"<{PinningProperty}>true</{PinningProperty}>";

    /// <summary>What to write by hand to pin <paramref name="package"/> at <paramref name="version"/>, for a repository whose layout is not known.</summary>
    public static string ManualFix(string package, string version) =>
        $"With central package management, add {CentralLine(package, version)} to Directory.Packages.props and {PinningLine} to its PropertyGroup; "
        + $"without it, add {ReferenceLine(package, version)} to the project that pulls the package. Then run dotnet restore --force-evaluate.";

    /// <summary>The pin over <paramref name="candidates"/>, the project and MSBuild files <see cref="NuGetBump"/> read for the request.</summary>
    public static DependencyBumpResult Plan(DependencyBumpRequest request, RepositoryFiles files, string directory, IReadOnlyList<string> candidates)
    {
        var central = files.NearestUp(directory, CentralFile);
        return central is not null && IsTrue(files, [central, .. candidates], CentralProperty)
            ? Central(request, files, central, candidates)
            : Direct(request, files, candidates);
    }

    private static DependencyBumpResult Central(DependencyBumpRequest request, RepositoryFiles files, string central, IReadOnlyList<string> candidates)
    {
        var package = request.PackageName;
        var target = request.TargetVersion;
        var manual = $"In {central}: {CentralLine(package, target)} in an ItemGroup and {PinningLine} in a PropertyGroup, then dotnet restore --force-evaluate.";
        if (DeclaredOutside(request, files, candidates, central) is { } declared) return NotPinnable(declared, manual);

        var text = files.Read(central)!;
        var versions = MsBuildDocument.ReadVersions(text, package)!;
        if (versions.Count > 1)
            return NotPinnable($"'{central}' declares {package} {versions.Count} times: which declaration applies is not for a pin to guess.", manual);
        var pinning = Values(files, [central, .. candidates], PinningProperty);
        var off = pinning.FindIndex(found => !IsTrueValue(found.Value));
        if (off >= 0)
            return NotPinnable(
                $"'{pinning[off].Path}' line {pinning[off].Line} sets {PinningProperty} to '{pinning[off].Value}': the repository keeps central versions off transitive packages on purpose, so {package} is not pinned for it.",
                manual);

        var changes = new List<DependencyBumpChange>();
        var content = text;
        string? error = null;
        if (versions.Count == 1)
        {
            var existing = versions[0];
            if (VersionComparators.Compare(Ecosystem, existing.Value!, target) == VersionOrder.Less)
            {
                content = MsBuildDocument.Replace(content, versions, target, out error);
                changes.Add(new DependencyBumpChange($"{existing.ElementName} {package} {existing.Value} -> {target} (transitive pin)", existing.Line));
            }
        }
        else
        {
            content = MsBuildInsertion.AddItem(content, "PackageVersion", package, target, out error);
            if (content is not null) changes.Add(new DependencyBumpChange($"PackageVersion {package} {target} added (transitive pin)", LineOf(content, CentralLine(package, target))));
        }

        if (content is not null && pinning.Count == 0)
        {
            content = MsBuildInsertion.AddProperty(content, PinningProperty, "true", CentralProperty, out error);
            if (content is not null) changes.Add(new DependencyBumpChange($"{PinningProperty} true added", LineOf(content, PinningLine)));
        }

        if (content is null)
            return DependencyBumpResult.Refused(DependencyBumpRefusal.EditNotVerified, $"The edit of '{central}' was refused: {error}") with { ManualFix = manual };
        if (changes.Count == 0)
        {
            var lagging = DependencyBumpResult.Refused(DependencyBumpRefusal.NothingToChange,
                $"'{central}' already pins {package} at {versions[0].Value} with {PinningProperty} on, yet {request.CurrentVersion} is resolved: the lock file lags behind.");
            return lagging with { ManualFix = $"Run dotnet restore --force-evaluate next to the lock files of '{central}' and commit them." };
        }
        return Done(request, files, new DependencyBumpFileEdit(central, content, changes),
            $"{package} {request.CurrentVersion} only comes in through another package: pinned at {target} in {central} (central package management, transitive pinning on).");
    }

    private static DependencyBumpResult Direct(DependencyBumpRequest request, RepositoryFiles files, IReadOnlyList<string> candidates)
    {
        var package = request.PackageName;
        var target = request.TargetVersion;
        var projects = candidates.Where(path => NuGetProjectFiles.IsProjectFile(RepositoryFiles.NameOf(path))).ToList();
        var manual = $"In the project that pulls {package}: {ReferenceLine(package, target)} in an ItemGroup, then dotnet restore --force-evaluate.";
        if (projects.Count != 1)
            return NotPinnable(
                projects.Count == 0
                    ? $"No project file was given next to '{request.SourcePath}': there is no project to pin {package} in."
                    : $"{projects.Count} projects sit next to '{request.SourcePath}' ({string.Join(", ", projects)}): which of them pulls {package} is not for a pin to guess.",
                manual);
        var project = projects[0];
        manual = $"In {project}: {ReferenceLine(package, target)} in an ItemGroup, then dotnet restore --force-evaluate.";
        if (DeclaredOutside(request, files, candidates, null) is { } declared) return NotPinnable(declared, manual);

        var content = MsBuildInsertion.AddItem(files.Read(project)!, "PackageReference", package, target, out var error);
        if (content is null)
            return DependencyBumpResult.Refused(DependencyBumpRefusal.EditNotVerified, $"The edit of '{project}' was refused: {error}") with { ManualFix = manual };
        return Done(request, files,
            new DependencyBumpFileEdit(project, content,
                [new DependencyBumpChange($"PackageReference {package} {target} added (transitive pin)", LineOf(content, ReferenceLine(package, target)))]),
            $"{package} {request.CurrentVersion} only comes in through another package: pinned at {target} by an explicit reference in {project} (no central package management).");
    }

    private static DependencyBumpResult Done(DependencyBumpRequest request, RepositoryFiles files, DependencyBumpFileEdit edit, string reason) =>
        DependencyBumpResult.Done([edit], NuGetProjectFiles.LocksToRefresh([request.PackageName], files, [edit]), reason);

    private static DependencyBumpResult NotPinnable(string reason, string manual) =>
        DependencyBumpResult.Refused(DependencyBumpRefusal.NotPinnable, reason) with { ManualFix = manual };

    /// <summary>A file other than <paramref name="central"/> that declares the package (at another version, or the bump would have raised it):
    /// adding a pin beside it would leave two versions to choose from.</summary>
    private static string? DeclaredOutside(DependencyBumpRequest request, RepositoryFiles files, IReadOnlyList<string> candidates, string? central)
    {
        foreach (var path in candidates.Where(path => path != central))
        {
            if (MsBuildDocument.ReadVersions(files.Read(path)!, request.PackageName) is [var first, ..])
                return $"'{path}' line {first.Line} already declares {request.PackageName} as '{first.Value}': raise that declaration to {request.TargetVersion} rather than add a second one.";
        }

        return null;
    }

    private static bool IsTrue(RepositoryFiles files, IEnumerable<string> paths, string property) =>
        Values(files, paths, property).Exists(found => IsTrueValue(found.Value));

    private static bool IsTrueValue(string? value) => string.Equals(value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    private static List<(string Path, int Line, string? Value)> Values(RepositoryFiles files, IEnumerable<string> paths, string property) =>
        [.. paths.Distinct(StringComparer.Ordinal)
            .SelectMany(path => (MsBuildDocument.ReadProperties(files.Read(path)!, name => name == property) ?? [])
                .Select(found => (path, found.Line, found.Value)))];

    private static int LineOf(string text, string part) => text[..text.IndexOf(part, StringComparison.Ordinal)].Count(c => c == '\n') + 1;
}
