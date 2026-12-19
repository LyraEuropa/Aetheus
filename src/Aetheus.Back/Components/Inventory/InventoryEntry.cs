// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Inventory;

/// <summary>A package as a manifest states it, before normalization.</summary>
internal sealed record InventoryEntry(
    string Ecosystem,
    string Name,
    string Version,
    bool IsDirect,
    ProjectInventoryItemKind Kind = ProjectInventoryItemKind.Dependency,
    string? SourcePath = null);

/// <summary>Why an inventory is not complete. Stored as <c>code:technology=count</c>, for the page to translate.</summary>
internal sealed record InventoryGap(string Code, string? Technology = null);

/// <summary>The ecosystem names of OSV, plus the two that have no advisory feed of their own yet.</summary>
internal static class InventoryEcosystems
{
    public const string NuGet = "NuGet";
    public const string Npm = "npm";
    public const string Packagist = "Packagist";
    public const string PyPI = "PyPI";
    public const string Maven = "Maven";
    public const string Go = "Go";
    public const string Crates = "crates.io";
    public const string RubyGems = "RubyGems";
    public const string Debian = "Debian";
    public const string Alpine = "Alpine";
    public const string Ubuntu = "Ubuntu";
    public const string Docker = "docker";

    /// <summary>A runtime named as in the endoflife.date products: dotnet, nodejs, php, go.</summary>
    public const string Runtime = "runtime";
}

/// <summary>The stable reason codes of <see cref="InventoryGap"/>.</summary>
internal static class InventoryGapCodes
{
    public const string NoRepository = "no-repository";
    public const string AddressOnly = "repository-address-only";
    public const string RepositoryEmpty = "repository-empty";
    public const string RepositoryUnreadable = "repository-unreadable";
    public const string ReleaseCommitNotFound = "release-commit-not-found";
    public const string CandidateCommitNotFound = "candidate-commit-not-found";
    public const string NoManifest = "no-recognized-manifest";
    public const string NoLockFile = "no-lock-file";
    public const string NotRead = "technology-not-read";
    public const string Unreadable = "file-unreadable";
    public const string FileTooLarge = "file-too-large";
    public const string FileLimit = "file-limit";
    public const string ItemLimit = "item-limit";
    public const string Unpinned = "unpinned-version";

    /// <summary>R14-2 verification: an MSBuild input that is not read (a response file, a project file of another kind than C#, F# or Visual
    /// Basic, a project or imported file in a folder of installed or generated code, a file imported by an absolute, computed or outside
    /// path): what it brings to the restore is not known.</summary>
    public const string MsBuildFileNotRead = "msbuild-file-not-read";

    /// <summary>R14-2 fifth verification: a <c>PackageReference</c> or <c>PackageVersion</c> that names its package by something else than a
    /// single NuGet id (a property, a list, a wildcard): what it brings is not known.</summary>
    public const string UnresolvedPackageName = "unresolved-package-name";

    /// <summary>R14-2 sixth verification: a NuGet lock file no project uses (a <c>packages.lock.json</c> beside several projects or beside a
    /// project that has its own <c>packages.&lt;project&gt;.lock.json</c>, a <c>packages.&lt;name&gt;.lock.json</c> of no project, a name
    /// cased otherwise, which NuGet on Linux does not find): it may state what no build restores.</summary>
    public const string LockFileNotUsed = "lock-file-not-used";

    /// <summary>R14-2 seventh verification: an MSBuild file that names <c>NuGetLockFilePath</c>: NuGet then reads and writes the lock file at
    /// that path only, and the lock file of the usual name beside the project states what no build restores.</summary>
    public const string LockFilePathSet = "lock-file-path-set";

    /// <summary>R14-2 seventh verification: a NuGet lock file without its <c>dependencies</c>, or with a package without a <c>resolved</c>
    /// version: it states no version for what its project restores.</summary>
    public const string IncompleteLockFile = "incomplete-lock-file";

    /// <summary>R14-2 r14c: an MSBuild file with a <c>PackageDownload</c> (any case): NuGet downloads that package at restore and never
    /// states it in the lock file (proved with NuGet of SDK 11.0.101), so a fixed lock file says nothing of it.</summary>
    public const string PackageDownloadNotLocked = "package-download-not-locked";

    /// <summary>R14-2 sixth verification: a submodule, a symbolic link or a <c>.gitmodules</c> file: content the tree points to and the
    /// inventory never reads, for any technology (stored without one).</summary>
    public const string LinkedContentNotRead = "linked-content-not-read";

    /// <summary>The stored reason was cut to fit its column: some gaps are not listed, so the reason no longer says all that is missing.</summary>
    public const string ReasonTruncated = "reason-truncated";
    public const string UnresolvedImage = "unresolved-image";
    public const string Oversized = "oversized-entry";
    public const string NoSbom = "no-sbom";
    public const string SbomTruncated = "sbom-truncated";
    public const string UnmappedComponent = "unmapped-component";

    /// <summary>A server linked to several projects: nothing says which of them runs its images, so none gets them.</summary>
    public const string SharedServer = "shared-server";

    /// <summary>A project server that names no registered server (an external host): no agent reports its images.</summary>
    public const string ServerNotRegistered = "server-not-registered";

    /// <summary>An image with no repository or no tag (<c>&lt;none&gt;</c>): it names nothing to look an advisory up by.</summary>
    public const string UntaggedImage = "untagged-image";
}
