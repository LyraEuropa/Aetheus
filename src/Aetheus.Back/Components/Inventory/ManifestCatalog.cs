// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Inventory;

internal enum ManifestKind
{
    PackagesLock,
    CentralPackages,
    DotnetProject,
    GlobalJson,
    NpmLock,
    PnpmLock,
    YarnLock,
    PackageJson,
    Nvmrc,
    ComposerLock,
    ComposerJson,
    PythonRequirements,
    PythonProject,
    PoetryLock,
    UvLock,
    CargoLock,
    MavenPom,
    GoMod,
    Dockerfile,
    Gradle,
    RubyLock,

    /// <summary>An MSBuild file a project may import (<c>Directory.Build.props</c>, any other <c>.props</c> or <c>.targets</c>, the user file
    /// <c>App.csproj.user</c> MSBuild imports beside its project): read only for
    /// the files it imports in turn (R14-2 verification, see <see cref="MsBuildImports"/>), never for packages.</summary>
    MsBuildImport,

    /// <summary>An MSBuild input the inventory does not read (R14-2 verification): a response file (<c>Directory.Build.rsp</c>, any
    /// <c>.rsp</c>, which passes properties on), a project file of another kind than C#, F# or Visual Basic (<c>.proj</c>, <c>.sqlproj</c>,
    /// any <c>.*proj</c>), or a project or imported file in a folder of installed or generated code. Its presence is a gap of .NET: what it
    /// does to the restore is not known.</summary>
    MsBuildOpaque,

    /// <summary>R14-2 sixth verification: content the tree only points to, never holds: a submodule or a symbolic link (listed apart by
    /// <see cref="ProjectSourceTree.Links"/>), or the <c>.gitmodules</c> file that declares submodules. A gap of no technology: what it
    /// brings, to any technology, is not known.</summary>
    LinkedContent,

    /// <summary>A solution (<c>.sln</c>, <c>.slnx</c>, <c>.slnf</c>): read only for the paths of the projects it builds (R14-2 seventh
    /// verification, see <see cref="SolutionFiles"/>), never for packages.</summary>
    Solution
}

/// <summary>Recognizes the files an inventory reads, and those of a technology it does not read.</summary>
internal static class ManifestCatalog
{
    /// <summary>Folders of installed or generated code: what they hold is stated by a manifest elsewhere.</summary>
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.Ordinal)
    {
        "node_modules", "bower_components", "vendor", "bin", "obj", "dist", ".git", ".venv", "venv", "__pycache__", "target"
    };

    private static readonly Dictionary<string, ManifestKind> ByFileName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["packages.lock.json"] = ManifestKind.PackagesLock,
        ["Directory.Packages.props"] = ManifestKind.CentralPackages,
        ["global.json"] = ManifestKind.GlobalJson,
        ["package-lock.json"] = ManifestKind.NpmLock,
        ["npm-shrinkwrap.json"] = ManifestKind.NpmLock,
        ["pnpm-lock.yaml"] = ManifestKind.PnpmLock,
        ["yarn.lock"] = ManifestKind.YarnLock,
        ["package.json"] = ManifestKind.PackageJson,
        [".nvmrc"] = ManifestKind.Nvmrc,
        ["composer.lock"] = ManifestKind.ComposerLock,
        ["composer.json"] = ManifestKind.ComposerJson,
        ["pyproject.toml"] = ManifestKind.PythonProject,
        ["poetry.lock"] = ManifestKind.PoetryLock,
        ["uv.lock"] = ManifestKind.UvLock,
        ["Cargo.lock"] = ManifestKind.CargoLock,
        ["pom.xml"] = ManifestKind.MavenPom,
        ["go.mod"] = ManifestKind.GoMod,
        ["build.gradle"] = ManifestKind.Gradle,
        ["build.gradle.kts"] = ManifestKind.Gradle,
        ["Gemfile.lock"] = ManifestKind.RubyLock,
        [".gitmodules"] = ManifestKind.LinkedContent
    };

    private const string LockPrefix = "packages.";
    private const string LockSuffix = ".lock.json";
    private const string ProjectUserSuffix = ".user";

    public static ManifestKind? Classify(string path)
    {
        var segments = path.Split('/');
        var name = segments[^1];
        // R14-2 verification: an MSBuild input in such a folder is not read, but it may be built (a vendored project): it is said, never hidden.
        if (segments[..^1].Any(SkippedFolders.Contains)) return IsMsBuildInput(name) ? ManifestKind.MsBuildOpaque : null;
        if (ByFileName.TryGetValue(name, out var kind)) return kind;
        // NuGet's lock file of one project among several: packages.<project>.lock.json (which project it serves is the collector's call).
        if (IsProjectLock(name)) return ManifestKind.PackagesLock;
        return ClassifyDotnet(name)
               ?? (name.StartsWith("requirements", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                   ? ManifestKind.PythonRequirements
                   : IsDockerfile(name) ? ManifestKind.Dockerfile : null);
    }

    private static bool IsProjectLock(string name) =>
        name.StartsWith(LockPrefix, StringComparison.OrdinalIgnoreCase) && name.EndsWith(LockSuffix, StringComparison.OrdinalIgnoreCase)
        && name.Length > LockPrefix.Length + LockSuffix.Length;

    /// <summary>The MSBuild files by their extension: a project, a solution, an imported file, an input the inventory does not read.</summary>
    private static ManifestKind? ClassifyDotnet(string name)
    {
        if (IsProjectFile(name)) return ManifestKind.DotnetProject;
        if (SolutionFiles.IsSolution(name)) return ManifestKind.Solution;
        if (IsImportedFile(name)) return ManifestKind.MsBuildImport;
        return name.EndsWith(".rsp", StringComparison.OrdinalIgnoreCase) || IsAnyProjectFile(name) ? ManifestKind.MsBuildOpaque : null;
    }

    public static string Technology(ManifestKind kind) => kind switch
    {
        ManifestKind.PackagesLock or ManifestKind.CentralPackages or ManifestKind.DotnetProject or ManifestKind.GlobalJson
            or ManifestKind.MsBuildImport or ManifestKind.MsBuildOpaque or ManifestKind.Solution => "dotnet",
        ManifestKind.NpmLock or ManifestKind.PnpmLock or ManifestKind.YarnLock or ManifestKind.PackageJson or ManifestKind.Nvmrc => "javascript",
        ManifestKind.ComposerLock or ManifestKind.ComposerJson => "php",
        ManifestKind.PythonRequirements or ManifestKind.PythonProject or ManifestKind.PoetryLock or ManifestKind.UvLock => "python",
        ManifestKind.MavenPom or ManifestKind.Gradle => "java",
        ManifestKind.GoMod => "go",
        ManifestKind.CargoLock => "rust",
        ManifestKind.RubyLock => "ruby",
        ManifestKind.LinkedContent => "git",
        _ => "docker"
    };

    private static bool IsProjectFile(string name) =>
        name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase);

    /// <summary>An MSBuild project file of any kind: an extension made of letters and digits that ends with <c>proj</c> (<c>.proj</c>,
    /// <c>.csproj</c>, <c>.sqlproj</c>, <c>.vcxproj</c>...).</summary>
    private static bool IsAnyProjectFile(string name)
    {
        var dot = name.LastIndexOf('.');
        if (dot < 0) return false;
        var extension = name[(dot + 1)..];
        return extension.EndsWith("proj", StringComparison.OrdinalIgnoreCase) && extension.All(char.IsAsciiLetterOrDigit);
    }

    /// <summary>A file MSBuild imports into a project: a <c>.props</c>, a <c>.targets</c>, or the user file of a project
    /// (<c>App.csproj.user</c>), which MSBuild imports on its own beside the project (R14-2 eighth verification: it may move the lock file).</summary>
    private static bool IsImportedFile(string name) =>
        name.EndsWith(".props", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)
        || (name.EndsWith(ProjectUserSuffix, StringComparison.OrdinalIgnoreCase) && IsAnyProjectFile(name[..^ProjectUserSuffix.Length]));

    /// <summary>A file MSBuild reads when it restores: a project, an imported file, a response file.</summary>
    private static bool IsMsBuildInput(string name) =>
        IsAnyProjectFile(name) || IsImportedFile(name) || name.EndsWith(".rsp", StringComparison.OrdinalIgnoreCase);

    private static bool IsDockerfile(string name) =>
        name.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Containerfile", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".dockerfile", StringComparison.OrdinalIgnoreCase);
}
