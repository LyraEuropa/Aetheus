// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Shared;

/// <summary>
/// O-11: the global lists of libraries, vaults, releases and environments group their rows by project, as
/// the Supervision does. The group is the list's Project column; the rows that belong to no project share
/// one group, named by <c>NoProject</c>.
/// </summary>
internal static class ProjectGroups
{
    /// <summary>The key of the Project column the rows are grouped on, also the group the server orders first.</summary>
    public const string Key = PaginationRequest.GroupByProject;

    /// <summary>The header of a project's group: its name, or "no project", then its row count.</summary>
    public static Func<object?, int, string> Label(IStringLocalizer<AppStrings> localizer) => (value, count) =>
        $"{(value is string name && !string.IsNullOrWhiteSpace(name) ? name : localizer["NoProject"].Value)} ({count})";
}
