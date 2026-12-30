// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Auth;

/// <summary>Why an agent installation is refused (<c>ApiError.Code</c> of <c>POST api/auth/register</c> and
/// <c>POST api/auth/registration-token-check</c>). The installers read these codes: never rename one.</summary>
public static class EnrollmentRefusalCodes
{
    /// <summary>The token already installed an agent: it serves once.</summary>
    public const string TokenUsed = "RegistrationTokenUsed";

    /// <summary>The token was never used and outlived its lifetime.</summary>
    public const string TokenExpired = "RegistrationTokenExpired";

    /// <summary>No such token: the same answer for a mistyped, deleted, foreign or made-up value.</summary>
    public const string TokenUnknown = "RegistrationTokenUnknown";

    /// <summary>The machine is still an active server of another organization, which is never named.</summary>
    public const string ServerActiveElsewhere = "ServerActiveInAnotherOrganization";

    /// <summary>The server was retired, moved or reinstalled between the check and the installation. The token is still
    /// valid: running the installation again is enough.</summary>
    public const string ServerChanged = "ServerChangedMeanwhile";
}
