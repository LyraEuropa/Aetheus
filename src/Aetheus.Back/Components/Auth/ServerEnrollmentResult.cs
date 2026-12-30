// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Auth;

/// <summary>The outcome of an enrollment: the server's credentials, or the exact reason it was refused.</summary>
public sealed record ServerEnrollmentResult(ServerRegistrationResponse? Response, EnrollmentRefusal? Refusal);

/// <summary>One reason per refusal (<see cref="EnrollmentRefusalCodes"/>) with its message, which never carries the
/// token nor anything of another organization.</summary>
public sealed record EnrollmentRefusal(string Code, string Message)
{
    public static readonly EnrollmentRefusal TokenUsed = new(EnrollmentRefusalCodes.TokenUsed,
        "This registration token was already used: a token installs one agent only. Generate a new one in the web UI.");

    public static readonly EnrollmentRefusal TokenExpired = new(EnrollmentRefusalCodes.TokenExpired,
        "This registration token has expired. Generate a new one in the web UI.");

    public static readonly EnrollmentRefusal TokenUnknown = new(EnrollmentRefusalCodes.TokenUnknown,
        "This registration token is not known to this server. Copy it again, or generate a new one in the web UI.");

    public static readonly EnrollmentRefusal ServerActiveElsewhere = new(EnrollmentRefusalCodes.ServerActiveElsewhere,
        "This machine is still an active server of another organization. Retire it there, or move it, before installing it here.");

    public static readonly EnrollmentRefusal ServerChanged = new(EnrollmentRefusalCodes.ServerChanged,
        "This server was changed during the installation (retired, moved or reinstalled). Run the installation again: the token was not used.");
}
