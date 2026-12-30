// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Shared.Components.Organizations;

namespace Aetheus.Front.Components.Shared;

/// <summary>Say a refusal the API states with a known <see cref="ApiError.Code"/> in the user's language, so the
/// global notifier and a caller that shows the refusal itself give the same sentence; null for an unknown code,
/// the caller then falls back to the server's message.</summary>
internal static class ApiErrorCodeText
{
    private static readonly Dictionary<string, string> ResourceKeys = new(StringComparer.Ordinal)
    {
        // PLAN-003 P3-2: a sign-in e-mail another account holds, from any user form.
        [UserErrorCodes.EmailInUse] = "UserEmailInUse",
        // M6 / O-18: the last Owner of an organization is never removed nor demoted.
        [OrganizationErrorCodes.LastOwner] = "OrganizationLastOwner",
        // O-21: one's own account, the last site administrator, the Owner level, an organization still owning resources.
        [UserErrorCodes.OwnAccount] = "UserOwnAccount",
        [UserErrorCodes.LastAdministrator] = "UserLastAdministrator",
        [OrganizationErrorCodes.OwnerLevelNeedsFullAdministration] = "OrganizationOwnerLevelNeedsFullAdministration",
        [OrganizationErrorCodes.StillOwnsResources] = "OrganizationStillOwnsResources",
        [OrganizationErrorCodes.RoleRightsNotHeld] = "OrganizationRoleRightsNotHeld",
        [OrganizationErrorCodes.MemberHoldsRightsNotHeld] = "OrganizationMemberHoldsRightsNotHeld",
        // O-31b: Aetheus reboots Linux hosts only.
        [ServerRebootErrorCodes.WindowsServer] = "ServerRebootWindowsUnsupported",
        // R15-8: the refusals of "Mettre à jour le serveur".
        [ServerSystemUpdateErrorCodes.WindowsServer] = "ServerSystemUpdateWindowsUnsupported",
        [ServerSystemUpdateErrorCodes.NotGranted] = "ServerSystemUpdateNotGranted",
        [ServerSystemUpdateErrorCodes.ServerBusy] = "ServerSystemUpdateServerBusy",
        [ServerSystemUpdateErrorCodes.PackagesBusy] = "ServerSystemUpdatePackagesBusy",
        // ORG25-3: a server that cannot go to another organization.
        [ServerMoveRefusalCodes.InUse] = "ServerMoveInUse",
        [ServerMoveRefusalCodes.AlreadyMoved] = "ServerMoveAlreadyMoved",
        [ServerMoveRefusalCodes.SameOrganization] = "ServerMoveSameOrganization",
        // A29-7: a validation pipeline whose packages still have their artifacts.
        [PipelineErrorCodes.PackagesStillKept] = "PipelinePackagesStillKept",
    };

    public static string? Describe(string? code, IStringLocalizer<AppStrings> localizer) =>
        code is not null && ResourceKeys.TryGetValue(code, out var key) ? localizer[key].Value : null;
}
