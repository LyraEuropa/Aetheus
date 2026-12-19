// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Front.Components.Projects;

/// <summary> What the deletion dialog says about a server Aetheus cannot clean. Recette R-74 (user decision
/// 2026-11-27): the end report of recette R-50 (what was deleted and what was not, in the dialog) is gone, since the
/// deletion now runs in the background and the projects list follows it on the project's tile; only the wording of a
/// server's state is left here. </summary>
internal static class ProjectDeletionReport
{
    internal static string StateText(ProjectDeletionServerState state, IStringLocalizer<AppStrings> localizer) => state switch
    {
        ProjectDeletionServerState.Offline => localizer["ProjectDeletionServerOffline"],
        ProjectDeletionServerState.AgentTooOld => localizer["ProjectDeletionServerAgentTooOld"],
        ProjectDeletionServerState.NoWriteAccess => localizer["ProjectDeletionServerNoWriteAccess"],
        _ => string.Empty
    };
}
