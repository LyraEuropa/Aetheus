// SPDX-License-Identifier: EUPL-1.2
using System.Net;

namespace Aetheus.Front.Components.Shared;

/// <summary>Recette R-74: how the server answered a project deletion request. Accepted: the deletion runs in the
/// background. Otherwise the refusal as the server said it (status, problem code, message), for the caller to show;
/// never reduced to a silent null.</summary>
public sealed record ProjectDeletionRequestResult(bool Accepted, HttpStatusCode? StatusCode = null, string? ErrorCode = null, string? ErrorMessage = null)
{
    public static ProjectDeletionRequestResult Started { get; } = new(true);

    /// <summary>The project is already being deleted (409, <see cref="ProjectDeletionErrorCodes.InProgress"/>).</summary>
    public bool AlreadyInProgress => ErrorCode == ProjectDeletionErrorCodes.InProgress;
}
