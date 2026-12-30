// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Shared.Components.Organizations;
using Aetheus.Shared.Components.Shared;
namespace Aetheus.Front.Components.Shared;

/// <summary>
/// Tracks the organizations the user may work in and the currently active one. A member may choose among its
/// memberships (<c>/api/organizations/me</c>); a site Admin, who belongs to no organization by default, may
/// choose among every organization the server lists as administered. Whoever has several may also choose "all of them"
/// (<see cref="Active"/> null,
/// <see cref="AllOrganizationsId"/> in the preference). The active org id is a user preference (R1-66), so it
/// survives reloads. It is the site's only choice (ORG25-1): every request and realtime connection carries it
/// (<see cref="OrganizationChoice"/>), and the shell starts the pages again on <see cref="Switched"/>.
/// The client only narrows what the server lists: each endpoint that takes an organization still refuses a
/// caller who is neither a member of it nor a site Admin, whatever this service holds.
/// Without a choice yet, a site Admin starts on every organization, so nothing seems to be missing; anyone else starts
/// on its first membership.
/// </summary>
public sealed class ActiveOrganizationService(
    ApiClient api, IUserPreferences preferences, AuthStateProvider auth, ILogger<ActiveOrganizationService>? logger = null,
    OrganizationChoice? choice = null, UnsavedChangesGate? unsaved = null)
{
    /// <summary>The choice that stands for every organization the user may read: the preference value and
    /// the option's value in the pickers.</summary>
    public const int AllOrganizationsId = 0;

    public IReadOnlyList<MyOrganizationDto> Available { get; private set; } = [];
    public MyOrganizationDto? Active { get; private set; }
    public bool IsLoaded { get; private set; }

    /// <summary>What a page that shows one organization at a time (the planner) works on: the one chosen, else the only one
    /// there is; null when the user has to pick one.</summary>
    public MyOrganizationDto? OnlyOne => Active ?? (Available is [var only] ? only : null);

    /// <summary>"All organizations" is a valid choice for a site Admin and for a member of several.</summary>
    public bool CanChooseAll => auth.IsAdmin || Available.Count > 1;

    /// <summary>True when a resource may be created for the whole platform, owned by no organization (ORG25-2): only by a
    /// site Admin with every organization chosen. The server refuses it otherwise.</summary>
    public bool CanCreateForPlatform => auth.IsAdmin && Active is null;

    /// <summary>True when a creation form still misses its organization: <paramref name="organizationId"/> is null while
    /// the user has organizations to choose from.</summary>
    public bool MustBeNamed(int? organizationId) => organizationId is null && Available.Count > 0;

    /// <summary>The list or the choice changed, whatever the reason (a load, a sign-out, a switch).</summary>
    public event Action? Changed;

    /// <summary>The user switched to another organization (or to all of them), after <see cref="Changed"/>: what the site
    /// shows is to be read again.</summary>
    public event Action? Switched;

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        var memberships = await api.Servers.GetMyOrganizationsAsync(ct).ConfigureAwait(false) ?? [];
        Available = auth.IsAdmin ? await AllOrganizationsAsync(memberships, ct).ConfigureAwait(false) : memberships;

        var stored = await TryGetStoredAsync().ConfigureAwait(false);
        Active = CanChooseAll && stored == AllOrganizationsId
            ? null
            : Available.FirstOrDefault(o => o.Id == stored) ?? (auth.IsAdmin ? null : memberships.FirstOrDefault());
        IsLoaded = true;
        choice?.Set(Active?.Id);
        Changed?.Invoke();
    }

    /// <summary>Chooses <paramref name="organizationId"/>, or every organization with
    /// <see cref="AllOrganizationsId"/> (<see cref="CanChooseAll"/>). An organization that is not in
    /// <see cref="Available"/> is ignored, and so is the choice of a user who keeps the unsaved work it would drop
    /// (<see cref="UnsavedChangesGate"/>).</summary>
    public async Task SetActiveAsync(int organizationId)
    {
        if (organizationId == AllOrganizationsId)
        {
            if (!CanChooseAll || Active is null || !await MayLeaveAsync().ConfigureAwait(false)) return;
            Active = null;
            await preferences.SetAsync(PreferenceKeys.ActiveOrganization, AllOrganizationsId).ConfigureAwait(false);
            AnnounceSwitch();
            return;
        }
        var match = Available.FirstOrDefault(o => o.Id == organizationId);
        if (match is null || (Active is not null && Active.Id == match.Id) || !await MayLeaveAsync().ConfigureAwait(false)) return;
        Active = match;
        await preferences.SetAsync(PreferenceKeys.ActiveOrganization, match.Id).ConfigureAwait(false);
        AnnounceSwitch();
    }

    private Task<bool> MayLeaveAsync() => unsaved?.MayDiscardAsync() ?? Task.FromResult(true);

    private void AnnounceSwitch()
    {
        choice?.Set(Active?.Id);
        Changed?.Invoke();
        Switched?.Invoke();
    }

    public void Clear()
    {
        Available = [];
        Active = null;
        IsLoaded = false;
        choice?.Set(null);
        Changed?.Invoke();
    }

    /// <summary>A site Admin's choices: the organizations the server lists as administered (every one for a site
    /// Admin), the memberships keeping their own role. A refused or failed list leaves the memberships alone, and
    /// says so in the log: the picker then offers fewer organizations than the Admin may reach.</summary>
    private async Task<IReadOnlyList<MyOrganizationDto>> AllOrganizationsAsync(IReadOnlyList<MyOrganizationDto> memberships, CancellationToken ct)
    {
        try
        {
            var administered = await api.Servers.GetAdministeredOrganizationsAsync(ct).ConfigureAwait(false);
            return
            [
                .. administered
                    .Select(organization => memberships.FirstOrDefault(m => m.Id == organization.Id)
                        ?? new MyOrganizationDto(organization.Id, organization.Name, string.Empty, OrganizationRole.Owner))
                    .Concat(memberships)
                    .DistinctBy(organization => organization.Id)
                    .OrderBy(organization => organization.Name, StringComparer.CurrentCultureIgnoreCase)
            ];
        }
        catch (HttpRequestException exception)
        {
            logger?.LogWarning(exception, "[Organizations] The administered organizations could not be read; the picker offers the memberships only");
            return memberships;
        }
    }

    private Task<int?> TryGetStoredAsync() => preferences.GetAsync<int?>(PreferenceKeys.ActiveOrganization);
}
