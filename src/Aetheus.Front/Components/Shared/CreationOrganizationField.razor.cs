// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Shared;

/// <summary>
/// The organization of a new resource (ORG25-2). Bound to the form's own value: set at once to the organization the
/// site is limited to, or to the only one the user may create in; otherwise null until the user picks one. Only the
/// organizations where the user may create the resource are offered. The form refuses to
/// submit while <see cref="ActiveOrganizationService.MustBeNamed"/> says one is missing, and sets
/// <see cref="ShowRequired"/> so the field says so.
/// </summary>
public partial class CreationOrganizationField
{
    [Inject] private ActiveOrganizationService Orgs { get; set; } = default!;
    [Inject] private PermissionService Permissions { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    [Parameter, EditorRequired] public string Id { get; set; } = string.Empty;

    /// <summary>What is created: an organization is offered when the user may create one of these there.</summary>
    [Parameter, EditorRequired] public ResourceType ResourceType { get; set; }

    [Parameter] public int? Value { get; set; }

    [Parameter] public EventCallback<int?> ValueChanged { get; set; }

    /// <summary>The form was submitted without an organization: the field shows its error.</summary>
    [Parameter] public bool ShowRequired { get; set; }

    private IEnumerable<MyOrganizationDto> Offered =>
        Orgs.Available.Where(organization => Permissions.CanCreateIn(ResourceType, organization.Id));

    private IReadOnlyList<LyraOption<int?>> Options =>
        [.. Offered.Select(organization => new LyraOption<int?>(organization.Id, organization.Name))];

    protected override Task OnInitializedAsync() =>
        Value is null && Implied() is { } implied ? ValueChanged.InvokeAsync(implied) : Task.CompletedTask;

    private int? Implied() =>
        Orgs.Active?.Id ?? (Offered.Take(2).ToArray() is [var only] ? only.Id : null);
}
