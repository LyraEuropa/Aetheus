// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Shared;

/// <summary>
/// The organization switcher of the Administration section (owner decision 2026-10-28): the organizations the
/// signed-in user administers (every one for a site Admin, from <c>api/organizations/administered</c>) and the
/// one chosen, which filters the section's pages. The choice is the site's own (<see cref="ActiveOrganizationService"/>,
/// ORG25-1), never a second one: choosing here switches the whole site, and the account menu's choice shows here. No
/// choice (null) means all of them. Reloaded when another user signs in.
/// </summary>
public sealed class AdministrationScopeService(ApiClient api, AuthStateProvider auth, ActiveOrganizationService active)
{
    private int? _loadedFor;

    public IReadOnlyList<AdministeredOrganizationDto> Organizations { get; private set; } = [];

    /// <summary>The organization chosen; null for all of them.</summary>
    public int? SelectedOrganizationId => active.Active?.Id;

    /// <summary>Loads the organizations once per signed-in user; a failed load leaves the list empty and is retried by the next call.</summary>
    public async Task EnsureLoadedAsync(CancellationToken ct = default)
    {
        if (_loadedFor is not null && _loadedFor == auth.UserId) return;
        try
        {
            Organizations = await api.Servers.GetAdministeredOrganizationsAsync(ct);
        }
        catch (Exception exception) when (exception is HttpRequestException or Polly.ExecutionRejectedException)
        {
            // Not marked as loaded: the next call retries instead of leaving the selector empty until the user changes.
            Organizations = [];
            return;
        }
        _loadedFor = auth.UserId;
    }

    /// <summary>Chooses <paramref name="organizationId"/> (null for all); an organization the user does not
    /// administer is ignored.</summary>
    public async Task SelectAsync(int? organizationId)
    {
        if (organizationId is { } id && Organizations.All(organization => organization.Id != id)) return;
        // The site's choice only accepts an organization of its own list: a click made before that list arrived would be lost.
        if (!active.IsLoaded) await active.RefreshAsync();
        await active.SetActiveAsync(organizationId ?? ActiveOrganizationService.AllOrganizationsId);
    }

    /// <summary>The organizations where the user holds <paramref name="organizationKey"/>, the key a page's API
    /// resolves its scope with: a page never offers (or requests) an organization its API would refuse. A null key
    /// (a site Admin's page, R-12) keeps every organization.</summary>
    public IReadOnlyList<AdministeredOrganizationDto> OrganizationsFor(string? organizationKey) =>
        [.. Organizations.Where(organization => organizationKey is null || organization.Holds(organizationKey))];

    /// <summary>The chosen organization as <paramref name="organizationKey"/>'s page sees it: the choice when the
    /// user holds that key there, else null (all), so a choice made on another page never reaches this page's API.</summary>
    public int? SelectedFor(string? organizationKey) =>
        SelectedOrganizationId is { } selected && Organizations.Any(organization => organization.Id == selected
            && (organizationKey is null || organization.Holds(organizationKey)))
            ? selected
            : null;

    /// <summary>The organization a page that works on one organization at a time uses: the one chosen (when valid
    /// for the page), else the first one holding the key; null when there is none.</summary>
    public int? SelectedOrFirstFor(string? organizationKey) =>
        SelectedFor(organizationKey) ?? OrganizationsFor(organizationKey).FirstOrDefault()?.Id;
}
