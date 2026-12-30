// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Shared.Components.Projects;

/// <summary>The package a library project publishes on nuget.org and what was last read there. A project that has one shows
/// this version, never the number of a release built on the platform.</summary>
public sealed record ProjectNuGetPackageDto
{
    [StringLength(ProjectNuGetPackageLimits.PackageIdMaxLength)]
    public string PackageId { get; init; } = string.Empty;

    /// <summary>The latest stable version read on nuget.org; null when none is known.</summary>
    [StringLength(ProjectNuGetPackageLimits.VersionMaxLength)]
    public string? Version { get; init; }

    /// <summary>When nuget.org last gave an answer about the package (UTC); null when it never did.</summary>
    public DateTime? CheckedAt { get; init; }

    public NuGetVersionState State { get; init; }
}

/// <summary>Sets the package a project publishes on nuget.org; a null or blank id means the project publishes none.</summary>
public sealed record SetProjectNuGetPackageRequest
{
    [StringLength(ProjectNuGetPackageLimits.PackageIdMaxLength)]
    [RegularExpression(ProjectNuGetPackageLimits.PackageIdPattern)]
    public string? PackageId { get; init; }
}

/// <summary>The bounds of a published package, shared by the request, the database and the settings form.</summary>
public static class ProjectNuGetPackageLimits
{
    public const int PackageIdMaxLength = 100;
    public const int VersionMaxLength = 64;

    /// <summary>The shape of a NuGet package id ("LyraEuropa.Blazor").</summary>
    public const string PackageIdPattern = @"^[A-Za-z0-9_]+([.\-][A-Za-z0-9_]+)*$";
}
