// SPDX-License-Identifier: EUPL-1.2

using Aetheus.Front.Components.Shared;

namespace Aetheus.Front.Components.Projects;

/// <summary>The words that tell the version of the application a project has deployed in production ("Version 1.8.0").
/// A project whose version the platform does not know says so; it never shows a made-up number. An opaque release name
/// (<c>c-</c> and a 40-character commit) is shortened the way <see cref="ShortId"/> shortens it, and the full value is the
/// tooltip (<see cref="FullValue"/>), so a dense row stays on one line.</summary>
internal static class ProjectDeployedVersionText
{
    /// <summary>"Version 1.8.0", or "Version unknown" when <paramref name="version"/> is null or blank. A long release name is
    /// shortened (<c>c-24682b25</c>).</summary>
    internal static string For(IStringLocalizer<AppStrings> localizer, string? version)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        return string.IsNullOrWhiteSpace(version)
            ? localizer["DeployedVersionUnknown"]
            : $"{localizer["Version"]} {ShortId.Shorten(version.Trim())}";
    }

    /// <summary>The full version, for the tooltip of a shortened one; null when the text already shows it all (or when no
    /// version is known), so a short version carries no tooltip.</summary>
    internal static string? FullValue(string? version)
    {
        var trimmed = version?.Trim();
        return string.IsNullOrEmpty(trimmed) || ShortId.Shorten(trimmed) == trimmed ? null : trimmed;
    }
}
