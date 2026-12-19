// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Dashboards;

public partial class DashboardEnlargeLink
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    /// <summary>The page showing the enlarged table.</summary>
    [Parameter, EditorRequired] public string Href { get; set; } = string.Empty;

    /// <summary>The name of the table, already localized, so the accessible name says which table is enlarged.</summary>
    [Parameter, EditorRequired] public string Title { get; set; } = string.Empty;
}
