// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Shared.Components.Organizations;

namespace Aetheus.Front.Components.Users;

/// <summary>
/// The Organizations tab of the user page: the organizations the account belongs to, those it can still join, and the
/// add, change-role and remove actions on its memberships. The page owns the account; this class asks it for the
/// route's id, the load generation (FRONT-024) and the re-read of the account's roles, and for a render when it changed.
/// </summary>
internal sealed class UserOrganizationMemberships(
    ApiClient api,
    NotifyHelper toast,
    LyraDialogService dialog,
    BusyVeil veil,
    IStringLocalizer<AppStrings> l,
    Func<int?> accountId,
    Func<int> loadGeneration,
    Func<Task<bool>> refreshAccountRoles,
    Func<Task> render)
{
    // Organizations tab (lazy-loaded on activation / deep-link).
    // R-10: the user's whole list is held here; the grid draws its window (sort, filters, page cut as it asks).
    // The list is read again only when stale (after a change), by the grid's own background read.
    private List<UserOrganizationDto> _userOrgs = [];
    private bool _stale;
    private Func<string, string>? _roleText;

    public List<UserOrganizationDto> Rows { get; private set; } = [];
    public int RowCount { get; private set; }
    public AetheusDataGrid<UserOrganizationDto>? Grid { get; set; }
    public List<OrganizationDto> AvailableOrgs { get; private set; } = [];
    public bool Loaded { get; private set; }
    public bool Loading { get; private set; }
    public bool Adding { get; private set; }
    public int? SelectedOrgId { get; set; }
    public OrganizationRole NewOrgRole { get; set; } = OrganizationRole.Member;

    public List<OrgRoleOption> RoleOptions => new()
    {
        new(OrganizationRole.Member, l["RoleMember"]),
        new(OrganizationRole.Maintainer, l["RoleMaintainer"]),
        new(OrganizationRole.Owner, l["RoleOwner"])
    };

    // The header filter shows the same words as the cells, built once for a stable delegate.
    public Func<string, string> RoleText => _roleText ??= value =>
        Enum.TryParse<OrganizationRole>(value, ignoreCase: true, out var role)
            ? RoleOptions.First(option => option.Value == role).Text
            : value;

    public sealed record OrgRoleOption(OrganizationRole Value, string Text);

    /// <summary>The page moved to another account: nothing read for the previous one stays.</summary>
    public void Reset()
    {
        _userOrgs = [];
        AvailableOrgs = [];
        Loaded = false;
        SelectedOrgId = null;
    }

    /// <summary>O-21: a role held for an organization gives or ends a membership; the tab reads them again.</summary>
    public void MarkMembershipsChanged()
    {
        Loaded = false;
        _stale = true;
    }

    public async Task LoadAsync()
    {
        if (accountId() is null or 0) return;
        var generation = loadGeneration();
        Loading = true;
        await render();
        try
        {
            var userOrgs = await api.Servers.GetUserOrganizationsAsync(accountId()!.Value);
            if (generation != loadGeneration()) return;
            _userOrgs = userOrgs;
            _stale = false;
            var memberOf = _userOrgs.Select(o => o.OrganizationId).ToHashSet();
            var available = new List<OrganizationDto>();
            const int pageSize = 200;
            for (var page = 1; ; page++)
            {
                var result = await api.Servers.GetOrganizationsAsync(null, page, pageSize);
                if (result is null) break;
                available.AddRange(result.Items.Where(o => !memberOf.Contains(o.Id)));
                if (page * pageSize >= result.TotalCount || result.Items.Count == 0) break;
            }
            if (generation != loadGeneration()) return;
            AvailableOrgs = available;
            Loaded = true;
        }
        finally
        {
            Loading = false;
            await render();
        }
    }

    public async Task LoadRowsAsync(GridLoadArgs args)
    {
        if (_stale && accountId() is { } userId)
        {
            var generation = loadGeneration();
            var fresh = await api.Servers.GetUserOrganizationsAsync(userId);
            if (generation != loadGeneration()) return;
            _userOrgs = fresh;
            _stale = false;
        }
        Rows = args.ToClientPage(_userOrgs);
        RowCount = args.ClientFilteredCount(_userOrgs);
    }

    /// <summary>One page of the export, cut from a read of the list with the grid's sort and column filters.</summary>
    public async Task<PaginatedResult<UserOrganizationDto>> ReadExportAsync(GridLoadArgs args)
    {
        var all = accountId() is { } userId ? await api.Servers.GetUserOrganizationsAsync(userId) : [];
        return new PaginatedResult<UserOrganizationDto> { Items = args.ToClientPage(all), TotalCount = args.ClientFilteredCount(all) };
    }

    private async Task ShowAsync(UserOrganizationDto org)
    {
        _stale = true;
        if (Grid is not null) await Grid.ShowRowAsync(org);
        else await LoadAsync();
    }

    public async Task OnAddOrg()
    {
        if (SelectedOrgId is null || accountId() is not { } userId) return;
        Adding = true;
        try
        {
            var organization = AvailableOrgs.FirstOrDefault(o => o.Id == SelectedOrgId.Value);
            var outcome = await api.Servers.AddOrganizationMemberAsync(SelectedOrgId.Value,
                new AddOrganizationMemberRequest { UserId = userId, Role = NewOrgRole });
            if (outcome.Value is { } member)
            {
                toast.Success("Saved", "Saved");
                SelectedOrgId = null;
                NewOrgRole = OrganizationRole.Member;
                await refreshAccountRoles();
                if (organization is null)
                {
                    await LoadAsync();
                    return;
                }
                AvailableOrgs.Remove(organization);
                // R-10: the membership shows at once as the server answered it; the read behind it confirms.
                await ShowAsync(new UserOrganizationDto(organization.Id, member.Id, organization.Name, organization.Slug, member.Role));
            }
            else
            {
                // O-21: a refusal says the server's reason, and is not reported as a client error.
                toast.Refused(outcome);
            }
        }
        finally
        {
            Adding = false;
        }
    }

    public async Task OnChangeOrgRole(UserOrganizationDto org, OrganizationRole role)
    {
        var outcome = await api.Servers.UpdateOrganizationMemberAsync(org.OrganizationId, org.MemberId,
            new UpdateOrganizationMemberRequest { Role = role });
        if (outcome.Value is { } updated)
        {
            toast.Success("Saved", "Saved");
            await refreshAccountRoles();
            await ShowAsync(org with { Role = updated.Role });
        }
        else
        {
            // O-21: the row keeps the level the server kept, and the reader gets its reason.
            toast.Refused(outcome);
        }
    }

    public async Task OnRemoveOrg(UserOrganizationDto org)
    {
        var confirmed = await dialog.Confirm(
            string.Format(l["ConfirmRemoveFromOrganization"].Value, org.Name),
            l["Remove"].Value,
            new LyraConfirmOptions { Destructive = true, OkButtonText = l["Remove"].Value, CancelButtonText = l["GoBack"].Value });
        if (confirmed != true) return;

        await veil.RunAsync(async () =>
        {
            var outcome = await api.Servers.RemoveOrganizationMemberAsync(org.OrganizationId, org.MemberId);
            if (outcome.IsSuccess)
            {
                await refreshAccountRoles();
                // R-10: the membership leaves the grid at once; the organization is offered again; the read behind confirms.
                _stale = true;
                AvailableOrgs = [.. AvailableOrgs.Append(new OrganizationDto(org.OrganizationId, org.Name, org.Slug, string.Empty, 0, 0, default, default))
                    .OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase)];
                if (Grid is not null) await Grid.HideRowAsync(org);
                else await LoadAsync();
                toast.Success("Deleted", "Saved");
            }
            else
            {
                toast.Refused(outcome, "DeleteFailed");
            }
        });
    }
}
