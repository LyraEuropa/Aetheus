// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Front.Components.Projects;

/// <summary>The sentence that says what was read on nuget.org about a project's published package.</summary>
internal static class ProjectNuGetPackageText
{
    internal static string Describe(IStringLocalizer<AppStrings> localizer, ProjectNuGetPackageDto package)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(package);
        var read = package.CheckedAt is { } at ? at.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : string.Empty;
        var key = package.State switch
        {
            NuGetVersionState.Published => "ProjectNuGetReadHint",
            NuGetVersionState.NotPublished => "ProjectNuGetNotPublishedHint",
            NuGetVersionState.Unreachable => package.Version is null ? "ProjectNuGetUnreachableHint" : "ProjectNuGetStaleHint",
            _ => "ProjectNuGetNotCheckedHint"
        };
        return string.Format(CultureInfo.CurrentCulture, localizer[key], package.PackageId, read);
    }
}
