// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// PLAN-003 L51: a stage that demands <c>shell.posix</c> runs its <c>shell:</c> steps under bash on the host. A Linux
/// agent always does; a Windows agent does when it reports Git for Windows' bash, and then receives those steps as
/// <see cref="ExecutorType.PosixShell"/> tasks. A container-isolated stage runs its steps in the container's own shell,
/// so it asks nothing of the host's.
/// </summary>
internal static class PipelineStagePosixShellNeeds
{
    /// <summary>True when the stage's host shell steps must run under bash.</summary>
    public static bool RequiresHostPosixShell(PipelineStageDefinition stage) =>
        RunnerDemands.RequiresPosixShell(stage.Demands) && stage.Isolation?.IsContainer != true;

    /// <summary>True when <paramref name="server"/> can take the stage as far as its shell is concerned.</summary>
    public static bool IsMetBy(PipelineStageDefinition stage, Server server) =>
        !RequiresHostPosixShell(stage) || RunnerDemands.SatisfiesPosixShell(server.OsType, server.AgentCapabilitiesJson);

    /// <summary>True when the stage's shell steps go to <paramref name="server"/> as POSIX scripts run by Git for Windows'
    /// bash, rather than as PowerShell (a Windows host) or as the native bash script (a Linux host).</summary>
    public static bool RunsUnderWindowsBash(PipelineStageDefinition stage, Server server, bool stageIsContainer) =>
        !stageIsContainer && RunnerDemands.RequiresPosixShell(stage.Demands)
        && OsTypeHelper.IsWindows(server.OsType, server.OsDescription);
}
