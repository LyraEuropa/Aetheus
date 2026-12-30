// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Shared.Components.Organizations;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.WebUtilities;

namespace Aetheus.Front.Components.Users;

public partial class UserEdit : IAsyncDisposable
{
    [Inject] private BusyVeil Veil { get; set; } = default!;
    [Inject] private HubConnectionFactory HubFactory { get; set; } = default!;
    private AdminEntitySubscription? _permissionChanges;
    private bool _disposed;

    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private NotifyHelper Toast { get; set; } = default!;
    [Inject] private LyraDialogService Dialog { get; set; } = default!;
    [Inject] private AuthStateProvider Auth { get; set; } = default!;
    [Inject] private PermissionService Permissions { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private BreadcrumbService Breadcrumb { get; set; } = default!;
    [Inject] private RealtimeSessionLifecycle RealtimeSession { get; set; } = default!;

    [Parameter] public int? Id { get; set; }

    private UserDto? _user;
    private UserModel _model = new();
    private bool _saving;
    private bool _savingRoles;
    // O-21: set while the roles shown may no longer be the account's (a membership changed on the Organizations tab).
    private bool _accountRolesStale;

    /// <summary>Set from the moment the displayed account's deletion is sent: its effective permissions are no longer read.</summary>
    private bool _deleting;
    private bool _savingFlags;
    private bool _loading;
    private PasswordChangeModel _passwordChange = new();
    private bool _changingPassword;
    private const int PasswordMinLength = PasswordPolicy.MinimumLength;
    private bool PasswordMeetsRules => _passwordChange.NewPassword.Length >= PasswordMinLength;
    private const int GeneratedPasswordLength = 20;
    private string? _generatedPassword;
    // The generated password is the account's since the last change, and still in the field: it can be copied.
    private string? _appliedPassword;
    private bool GeneratedPasswordInForce => _appliedPassword is not null && _appliedPassword == _passwordChange.NewPassword;
    private int? _previousId = int.MinValue;
    // FRONT-024: bumped on every change of account so an answer requested for a previous one is dropped.
    private int _loadGeneration;

    private List<EffectivePermissionDto>? _effectivePermissions;

    private LyraDataGrid<EffectivePermissionDto>? _permissionsGrid;

    /// <summary>A grant has no id of its own: it is the permission on a resource through one role.</summary>
    private static readonly Func<EffectivePermissionDto, object> PermissionKey =
        grant => (grant.ResourceType, grant.ResourceId, grant.Permission, grant.GrantedByRole);

    // The header filters show the same words as the cells, built once for stable delegates.
    private Func<string, string>? _plainText;
    private Func<string, string> PlainText => _plainText ??= value => L[value];

    private UserOrganizationMemberships? _orgs;
    internal UserOrganizationMemberships Orgs => _orgs ??= new(Api, Toast, Dialog, Veil, L,
        () => Id, () => _loadGeneration, RefreshAccountRolesAsync, () => InvokeAsync(StateHasChanged));

    protected override async Task OnParametersSetAsync()
    {
        if (!Auth.IsAdmin)
        {
            Nav.NavigateTo("/");
            return;
        }

        if (Id == _previousId) return;
        _previousId = Id;
        var generation = ResetForAccountChange();

        try
        {
            _loading = true;
            var user = await Api.Auth.GetUserDetailAsync(Id!.Value);
            // FRONT-024: the route moved to another account while this one was loading.
            if (generation != _loadGeneration) return;
            _user = user;
            if (_user is not null)
            {
                _model = new UserModel
                {
                    Username = _user.Username,
                    Email = _user.Email,
                    IsActive = _user.IsActive,
                    MustChangePassword = _user.MustChangePassword,
                    Roles = _user.Roles.ToList(),
                    OrganizationRoles = _user.OrganizationRoles.ToList()
                };
            }
            _loading = false;
        }
        catch (HttpRequestException)
        {
            // 401 on expired JWT - redirect handled by AuthProvider. Nothing of the previous account
            // is left on screen: ResetForAccountChange cleared it, so no mutation can target it.
            if (generation != _loadGeneration) return;
            _loading = false;
        }

        await LoadEffectivePermissions();
        // A user's effective permissions follow their roles, those roles' permissions and their
        // organizations; the admin hub says when any of them changed.
        // Left during the load: no connection is opened after DisposeAsync (it would never be disposed).
        if (_permissionChanges is null && !_disposed)
        {
            _permissionChanges = new AdminEntitySubscription(HubFactory);
            // Not awaited: the page renders when this method completes, so awaiting the hub start tied the
            // account (tabs, breadcrumb) to a realtime negotiation that can take up to SignalRStartTimeout
            // under load. StartAsync swallows a failed start itself, and _hub is set before it first yields,
            // so DisposeAsync always reaches the connection.
            _ = _permissionChanges.StartAsync(
                [AdminEntities.User, AdminEntities.Role, AdminEntities.Organization],
                () => InvokeAsync(async () =>
                {
                    // Told before the new list arrives, the grid marks the grants it did not
                    // hold.
                    if (_permissionsGrid is not null) await _permissionsGrid.RefreshAsync();
                    await LoadEffectivePermissions();
                    StateHasChanged();
                }));
        }

        Breadcrumb.Set(
            new BreadcrumbItem(L["Administration"], "/admin"),
            new BreadcrumbItem(L["Users"], "/users"),
            new BreadcrumbItem(_user?.Username ?? L["User"]));

        // Deep-link straight to the organizations tab: load it up front.
        if (string.Equals(CurrentTab(), "organizations", StringComparison.OrdinalIgnoreCase))
            await Orgs.LoadAsync();
    }

    /// <summary>
    /// FRONT-024: forgets everything shown for the previous account before the next one loads, so a
    /// failed or slow load never leaves account A's name above actions that target account B.
    /// </summary>
    private int ResetForAccountChange()
    {
        _user = null;
        _model = new UserModel();
        _passwordChange = new PasswordChangeModel();
        (_generatedPassword, _appliedPassword) = (null, null);
        _effectivePermissions = null;
        Orgs.Reset();
        // O-21 review: a re-read still owed belongs to the account left; the next one starts clean.
        _accountRolesStale = false;
        _deleting = false;
        return ++_loadGeneration;
    }

    /// <summary>
    /// The account a destructive action may target: the one displayed, and only while the route still
    /// names it. Captured before a confirmation so the action cannot drift to another account.
    /// </summary>
    private UserDto? DisplayedTarget() => _user is { } user && user.Id == Id ? user : null;

    private string? CurrentTab()
    {
        var query = QueryHelpers.ParseQuery(new Uri(Nav.Uri).Query);
        return query.TryGetValue("tab", out var value) ? value.ToString() : null;
    }

    // Slugs order: 0 general, 1 roles, 2 organizations, 3 security, 4 pipelines, 5 audit.
    private async Task OnTabChanged(int index)
    {
        if (index == 2 && !Orgs.Loaded)
            await Orgs.LoadAsync();
    }

    /// <summary>
    /// O-21: a membership added, changed or removed on the Organizations tab changes the roles the account holds for its
    /// organizations. The Roles tab saves the whole set it holds, so it is read again here: a later role save would
    /// otherwise send the set read when the page opened and undo the membership change.
    /// A read that fails leaves the roles marked stale: the next role save reads them again first (SaveRolesAsync),
    /// so nothing is blocked for good and no failure of this read reaches the page as an error. Returns true when read.
    /// </summary>
    private async Task<bool> RefreshAccountRolesAsync()
    {
        if (Id is not { } userId) return false;
        var generation = _loadGeneration;
        // The change itself is saved; until the account is read again the Roles tab does not save (SaveRolesAsync).
        _accountRolesStale = true;
        UserDto? fresh;
        try
        {
            fresh = await Api.Auth.GetUserDetailAsync(userId);
        }
        catch (HttpRequestException)
        {
            // Still stale: the next role save reads the account again, or says to reload when it cannot.
            return false;
        }
        if (generation != _loadGeneration) return false;
        if (fresh is null) return false;
        _accountRolesStale = false;
        _user = fresh;
        _model.Roles = [.. fresh.Roles];
        _model.OrganizationRoles = [.. fresh.OrganizationRoles];
        await LoadEffectivePermissions();
        return true;
    }

    internal async Task OnSubmit()
    {
        _saving = true;
        try
        {
            var editingCurrentUser = IsEditingCurrentUser;
            var outcome = await Api.Auth.UpdateUserAsync(Id!.Value, new UpdateUserRequest
            {
                Username = _model.Username,
                Email = string.IsNullOrWhiteSpace(_model.Email) ? null : _model.Email,
                IsActive = _user!.IsActive,
                MustChangePassword = _user.MustChangePassword,
                Roles = _model.Roles
            });
            if (outcome.IsSuccess)
            {
                _user = await Api.Auth.GetUserDetailAsync(Id!.Value);
                await LoadEffectivePermissions();
                if (editingCurrentUser)
                    Permissions.SetPermissions(_effectivePermissions ?? [], Auth.IsAdmin);
                Toast.Success("Saved", "UserSaved");
            }
            else
            {
                Toast.SaveFailed(outcome);
            }
        }
        finally
        {
            _saving = false;
        }
    }

    internal bool IsEditingCurrentUser =>
        string.Equals(_user?.Username, Auth.Username, StringComparison.OrdinalIgnoreCase);
    internal string? EditedUsername => _user?.Username;

    private Task OnMustChangePasswordChangedAsync(bool value) => UpdateFlagsAsync(_model.IsActive, value);

    private async Task OnActiveChangedAsync(bool value)
    {
        if (_user is null || value == _user.IsActive) return;
        UserPipelineHandover? handover = null;
        if (!value)
        {
            // The pipelines this user owns pass to another active user, or the admin says not to.
            handover = await AskPipelineHandoverAsync(
                _user.Username, string.Format(L["DeactivateUserConfirm"].Value, _user.Username), L["DeactivateUser"].Value, delete: false);
            if (handover is null) return;
        }

        await UpdateFlagsAsync(value, _model.MustChangePassword, handover);
    }

    private async Task<UserPipelineHandover?> AskPipelineHandoverAsync(string username, string message, string title, bool delete) =>
        await Dialog.OpenAsync<UserPipelineHandoverDialog>(title, new Dictionary<string, object?>
        {
            [nameof(UserPipelineHandoverDialog.Username)] = username,
            [nameof(UserPipelineHandoverDialog.Message)] = message,
            [nameof(UserPipelineHandoverDialog.Delete)] = delete,
            [nameof(UserPipelineHandoverDialog.DefaultTarget)] = Auth.Username,
        }, new LyraDialogOptions { Width = "560px", AutoFocusFirstElement = false }) as UserPipelineHandover;

    private async Task UpdateFlagsAsync(bool isActive, bool mustChangePassword, UserPipelineHandover? handover = null)
    {
        if (Id is null or 0 || _user is null || _savingFlags) return;
        var previousActive = _model.IsActive;
        var previousMustChange = _model.MustChangePassword;
        var editingCurrentUser = IsEditingCurrentUser;
        _model.IsActive = isActive;
        _model.MustChangePassword = mustChangePassword;
        _savingFlags = true;
        try
        {
            var outcome = await Api.Auth.UpdateUserAsync(Id.Value, new UpdateUserRequest
            {
                Username = _user.Username,
                Email = _user.Email,
                IsActive = isActive,
                MustChangePassword = mustChangePassword,
                Roles = _user.Roles,
                TransferPipelinesToUsername = handover?.TransferTo,
                ForceWithOwnedPipelines = handover?.Force ?? false
            });
            if (outcome.Value is not { } updated)
            {
                RestoreFlags(previousActive, previousMustChange);
                Toast.SaveFailed(outcome);
                return;
            }
            _user = updated;
            _model.IsActive = updated.IsActive;
            _model.MustChangePassword = updated.MustChangePassword;
            Toast.Success("Saved", "UserSaved");
            await EndOwnSessionIfDeactivatedAsync(updated, editingCurrentUser);
        }
        catch (HttpRequestException)
        {
            RestoreFlags(previousActive, previousMustChange);
            Toast.Error("Error", "SaveFailed");
        }
        finally
        {
            _savingFlags = false;
        }
    }

    // The save was refused: the switches go back to what they showed; the caller tells the reader why.
    private void RestoreFlags(bool isActive, bool mustChangePassword)
    {
        _model.IsActive = isActive;
        _model.MustChangePassword = mustChangePassword;
    }

    // Deactivating one's own account ends the session: the realtime connections stop and the login
    // page takes over.
    private async Task EndOwnSessionIfDeactivatedAsync(UserDto updated, bool editingCurrentUser)
    {
        if (!editingCurrentUser || updated.IsActive) return;
        await RealtimeSession.StopAsync();
        await Auth.LogoutAsync();
        Nav.NavigateTo(LoginRedirect.ToLogin(Nav));
    }

    private async Task OnDelete()
    {
        if (DisplayedTarget() is not { } target) return;
        // The confirmation also decides who takes over the pipelines the user owns.
        var handover = await AskPipelineHandoverAsync(target.Username, L["DeleteUserConfirm"].Value, L["DeleteUser"].Value, delete: true);
        // FRONT-024: the confirmed account, still the one on screen, and nobody else.
        if (handover is not null && DisplayedTarget()?.Id == target.Id)
        {
            // The hub announces the deletion to this very page before the answer comes back: from here on the
            // account is going, so its effective permissions are no longer read (they would answer 404).
            var deleted = false;
            _deleting = true;
            ApiOutcome<ApiDone, ApiError> outcome;
            try
            {
                outcome = await Api.Auth.DeleteUserAsync(target.Id, handover.TransferTo, handover.Force);
                deleted = outcome.IsSuccess;
            }
            finally
            {
                _deleting = deleted;
            }
            if (deleted)
            {
                Toast.Success("Deleted", "Deleted");
                Nav.NavigateTo("/users");
            }
            else
                // O-21: one's own account, the last administrator: the reason, not "delete failed" reported as an error.
                Toast.Refused(outcome, "DeleteFailed");
        }
    }

    private bool _sendingLink;
    private WelcomeMailResultDto? _linkResult;
    private string? _linkError;

    /// <summary>R-14: sends the person a new set-password link; the page says what became of the mail.</summary>
    private async Task OnSendPasswordLink()
    {
        if (DisplayedTarget() is not { } target || _sendingLink) return;
        _sendingLink = true;
        _linkResult = null;
        _linkError = null;
        try
        {
            var outcome = await Api.Auth.SendPasswordLinkAsync(target.Id);
            _linkResult = outcome.Value;
            // Only a mail that left is a success; NotConfigured and Failed stay in the card's alert.
            if (outcome.Value is { Status: WelcomeMailStatus.Sent } sent)
                Toast.Success("SendPasswordLink", "PasswordLinkMailSent", sent.To ?? string.Empty);
            else if (outcome.Value is { } notSent)
                PasswordLinkMailAlert.NotifyNotSent(Toast, notSent);
            else if (outcome.Value is null)
                _linkError = outcome.StatusCode == System.Net.HttpStatusCode.TooManyRequests
                    ? L["SendPasswordLinkTooMany"].Value
                    : L["SendPasswordLinkRefused"].Value;
        }
        finally
        {
            _sendingLink = false;
        }
    }

    // ORG25-9: drawn in the browser (cryptographic random) and held in the field only: nothing is sent before the
    // administrator confirms with the button. A new model, so an earlier refusal does not stay on the new value.
    private void GeneratePassword()
    {
        _generatedPassword = VaultSecretGenerator.Generate(new VaultSecretGenerationOptions(
            VaultSecretFormat.Characters, GeneratedPasswordLength, VaultSecretCharacterSets.All));
        _passwordChange = new PasswordChangeModel { NewPassword = _generatedPassword };
    }

    // The icon alone hides its answer in a tooltip: a clipboard the browser refuses is said on the page.
    private void OnPasswordCopied(bool copied)
    {
        if (!copied)
            Toast.Warning("CopyFailed", "ClipboardUnavailable");
    }

    private async Task OnChangePassword(PasswordChangeModel model)
    {
        // The button is always clickable; validate here and tell the user exactly why it failed
        // instead of silently doing nothing.
        if (!PasswordMeetsRules)
        {
            Toast.Warning("Error", "PasswordMinLength");
            return;
        }

        if (DisplayedTarget() is not { } target) return;
        _changingPassword = true;
        try
        {
            var status = await Api.Auth.ChangeUserPasswordAsync(target.Id, new ChangeUserPasswordRequest { NewPassword = model.NewPassword });
            if (status.Success)
            {
                Toast.Success("Saved", "PasswordChanged");
                // Nobody has read a generated password yet: it stays in the field until it is cleared, replaced or the page
                // is left. A typed one is known to who typed it, and leaves the field.
                _appliedPassword = model.NewPassword == _generatedPassword ? model.NewPassword : null;
                if (_appliedPassword is null) _passwordChange = new PasswordChangeModel();
            }
            else
            {
                Toast.Error("Error", "PasswordChangeFailed");
            }
        }
        finally
        {
            _changingPassword = false;
        }
    }

    private void OnInvalidPasswordSubmit(EditContext _)
    {
        Toast.Warning("Error", "PasswordMinLength");
    }

    private Task OnRolesChangedAsync(List<string> roles) =>
        SaveRolesAsync(roles, _model.OrganizationRoles);

    // R-47: a role held for an organization saves through the same autosave as the site-wide Admin role.
    private Task OnOrganizationRolesChangedAsync(List<OrganizationRoleAssignmentDto> organizationRoles) =>
        SaveRolesAsync(_model.Roles, organizationRoles);

    private async Task SaveRolesAsync(List<string> roles, List<OrganizationRoleAssignmentDto> organizationRoles)
    {
        if (Id is null or 0 || _user is null || _savingRoles) return;
        if (_accountRolesStale)
        {
            // O-21: the memberships changed and their re-read failed; the click was made on the old set, so it is not
            // saved. Read again now: the reader redoes the change on the fresh set, or reloads when it cannot be read.
            Toast.Warning("SaveRefused", await RefreshAccountRolesAsync() ? "AccountRolesReloaded" : "AccountRolesStale");
            return;
        }

        var previousRoles = _user.Roles.ToList();
        var previousOrganizationRoles = _user.OrganizationRoles.ToList();
        var editingCurrentUser = IsEditingCurrentUser;
        _model.Roles = roles.ToList();
        _model.OrganizationRoles = organizationRoles.ToList();
        _savingRoles = true;
        try
        {
            // Roles save independently so unsaved edits on the General tab are never submitted
            // as a side effect of a checkbox click.
            var outcome = await Api.Auth.UpdateUserAsync(Id.Value, new UpdateUserRequest
            {
                Username = _user.Username,
                Email = _user.Email,
                IsActive = _user.IsActive,
                MustChangePassword = _user.MustChangePassword,
                Roles = _model.Roles,
                OrganizationRoles = _model.OrganizationRoles
            });
            if (outcome.Value is not { } updated)
            {
                _model.Roles = previousRoles;
                _model.OrganizationRoles = previousOrganizationRoles;
                // O-18: "an organization keeps at least one Owner" is said as the server said it, not as a failure.
                Toast.SaveFailed(outcome);
                return;
            }

            _user = updated;
            _model.Roles = updated.Roles.ToList();
            _model.OrganizationRoles = updated.OrganizationRoles.ToList();
            // O-21: a role held for an organization gives or ends a membership; the Organizations tab reads them again.
            Orgs.MarkMembershipsChanged();
            Toast.Success("Saved", "UserSaved");

            try
            {
                await LoadEffectivePermissions();
                if (editingCurrentUser)
                    Permissions.SetPermissions(_effectivePermissions ?? [], Auth.IsAdmin);
            }
            catch (HttpRequestException ex)
            {
                // The role update already succeeded. In particular, changing the current user's roles
                // rotates their security stamp, so the follow-up permissions read can legitimately be 401.
                _effectivePermissions = null;
                Toast.Warning(
                    "Saved",
                    editingCurrentUser && ex.StatusCode == System.Net.HttpStatusCode.Unauthorized
                        ? "UserRolesSavedPermissionRefreshUnauthorized"
                        : "UserRolesSavedPermissionRefreshFailed");
            }
        }
        catch (HttpRequestException)
        {
            _model.Roles = previousRoles;
            _model.OrganizationRoles = previousOrganizationRoles;
            Toast.Error("Error", "SaveFailed");
        }
        finally
        {
            _savingRoles = false;
        }
    }

    private async Task LoadEffectivePermissions()
    {
        if (Id is null or 0 || _deleting) return;

        var generation = _loadGeneration;
        var summary = await Api.Auth.GetUserEffectivePermissionsAsync(Id!.Value);
        if (generation != _loadGeneration) return;
        _effectivePermissions = summary?.EffectivePermissions ?? [];
    }

    private static LyraTone GetPermissionBadgeStyle(Permission permission) => permission switch
    {
        Permission.Admin => LyraTone.Danger,
        Permission.Write => LyraTone.Warning,
        _ => LyraTone.Accent
    };

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        if (_permissionChanges is not null)
            await _permissionChanges.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private class UserModel
    {
        [Required(ErrorMessage = "UsernameRequired")]
        [StringLength(50, ErrorMessage = "UsernameTooLong")]
        public string Username { get; set; } = string.Empty;

        // PLAN-003 P3-2: the sign-in identifier.
        [Required(ErrorMessage = "EmailRequired")]
        [StringLength(200)]
        [EmailAddress(ErrorMessage = "EmailInvalid")]
        public string? Email { get; set; }

        public bool IsActive { get; set; } = true;
        public bool MustChangePassword { get; set; } = true;
        public List<string> Roles { get; set; } = [];
        public List<OrganizationRoleAssignmentDto> OrganizationRoles { get; set; } = [];
    }

    private sealed class PasswordChangeModel
    {
        [Required, StringLength(100, MinimumLength = PasswordMinLength)]
        public string NewPassword { get; set; } = string.Empty;
    }
}
