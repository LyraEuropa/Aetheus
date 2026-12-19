// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Front.Components.Pipelines;

/// <summary>
/// The choices of the "Source branch" drop-down on a pipeline's settings. Production defect of 2026-11-22: a pipeline
/// bound to a branch its repository no longer has showed an empty drop-down, which hid the stale value. That branch
/// is kept as the first choice, flagged as not found, so the user sees it and picks an existing one.
/// </summary>
internal static class PipelineSourceBranchChoices
{
    /// <summary>Whether the bound branch is missing from the repository's branches (a repository that lists none says
    /// nothing either way).</summary>
    internal static bool IsMissing(IReadOnlyCollection<string> branches, string? bound) =>
        branches.Count > 0 && !string.IsNullOrWhiteSpace(bound) && !branches.Contains(bound, StringComparer.Ordinal);

    /// <param name="branches">The repository's branches.</param>
    /// <param name="bound">The branch the pipeline is bound to.</param>
    /// <param name="notFoundFormat">The localized label of a missing branch, <c>{0}</c> being its name.</param>
    internal static IReadOnlyList<OmniOption<string>> Options(
        IReadOnlyCollection<string> branches, string? bound, string notFoundFormat)
    {
        var options = branches.ToOptions(branch => branch, branch => branch).ToList();
        if (IsMissing(branches, bound))
            options.Insert(0, new OmniOption<string>(bound!, string.Format(CultureInfo.CurrentCulture, notFoundFormat, bound)));
        return options;
    }
}
