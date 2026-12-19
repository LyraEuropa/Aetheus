// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Projects;

/// <summary>Recette R-74: the machine-readable reasons a project deletion request is refused, so the front says
/// them in the user's language.</summary>
public static class ProjectDeletionErrorCodes
{
    /// <summary>The project is already being deleted in the background (409).</summary>
    public const string InProgress = "ProjectDeletionInProgress";
}
