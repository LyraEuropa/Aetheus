// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Shared;

/// <summary>
/// The project that owns a resource which a project alone can own. Required, except for a site Admin with every
/// organization chosen, who may create for the whole platform, and for a resource that has no owner already (ORG25-2).
/// The form asks <see cref="Validate"/> before it saves.
/// </summary>
public partial class OwningProjectField
{
    [Inject] private ActiveOrganizationService Orgs { get; set; } = default!;
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    [Parameter, EditorRequired] public string Id { get; set; } = string.Empty;

    /// <summary>The projects offered; read here when the form has none loaded.</summary>
    [Parameter] public IReadOnlyList<ProjectDto>? Projects { get; set; }

    [Parameter] public int? Value { get; set; }

    [Parameter] public EventCallback<int?> ValueChanged { get; set; }

    /// <summary>Whether the resource being edited has no project as saved; null for a new one.</summary>
    [Parameter] public bool? SavedOwnerless { get; set; }

    private IReadOnlyList<ProjectDto> _loaded = [];
    private bool _showMissing;

    private bool MayBeOwnerless => Orgs.CanCreateForPlatform || SavedOwnerless is true;

    private IReadOnlyList<LyraOption<int?>> Options =>
        [.. (Projects ?? _loaded).Select(project => new LyraOption<int?>(project.Id, project.Name))];

    protected override async Task OnInitializedAsync()
    {
        if (Projects is null) _loaded = await Api.Projects.GetAllProjectsAsync();
    }

    /// <summary>True when the resource has a project or may do without; otherwise the field says one is missing.</summary>
    public bool Validate()
    {
        _showMissing = Value is null && !MayBeOwnerless;
        StateHasChanged();
        return !_showMissing;
    }
}
