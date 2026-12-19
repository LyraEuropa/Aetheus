// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Recette R-61: a runner whose agent has just restarted (a host reboot, typically) reports Docker unavailable until
/// the daemon answers, which takes a moment after boot. A container-isolated stage dispatched in that moment was
/// refused for good ("runner has no Docker available"). Within <see cref="Window"/> of the restart the agent reported,
/// the stage waits for the runner instead; past it, or with no restart on record, the fail-closed refusal of
/// <see cref="PipelineRunHelpers.CheckIsolationPolicy"/> applies unchanged. The restart comes from
/// <see cref="AgentRestartRegistry"/>, kept in memory: after a backend restart the refusal applies as before.
/// </summary>
internal static class RunnerDockerStartupWait
{
    /// <summary>How long after the agent reported its restart a missing Docker is read as still starting.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The waiting sentence when the stage's only obstacle on <paramref name="server"/> is a Docker that its freshly
    /// restarted agent has not reported yet; null otherwise (no container wanted, an invalid isolation contract, Docker
    /// reported, no restart on record, or a restart older than <see cref="Window"/>).
    /// </summary>
    public static string? Describe(
        string stageName, PipelineStageDefinition stageDef, Server server, AgentRestartInfo? restart, DateTime nowUtc)
    {
        // PLAN-002 L4: a scanner stage needs Docker as a container stage does, so it waits the same way.
        if (!PipelineStageDockerNeeds.RequiresDocker(stageDef)
            || PipelineIsolationHelpers.ValidateDefinition($"Stage '{stageName}'", stageDef.Isolation) is not null)
            return null;
        return DescribeWait($"Stage '{stageName}'", server, restart, nowUtc);
    }

    /// <summary>
    /// The same wait for a system stage (System:Prepare, System:Cleanup) under run-level container isolation: the
    /// waiting sentence when Docker is the only obstacle of <paramref name="runIsolation"/> on <paramref name="server"/>
    /// and its agent restarted within <see cref="Window"/>; null whenever
    /// <see cref="PipelineRunHelpers.CheckRunIsolationPolicy"/> must keep deciding (an invalid contract or a run-level
    /// toolchain, Docker reported, no restart on record, or an older restart).
    /// </summary>
    public static string? DescribeForRun(
        string systemStageName, PipelineIsolationDefinition? runIsolation, Server server, AgentRestartInfo? restart,
        DateTime nowUtc)
    {
        if (runIsolation?.IsContainer != true
            || !string.IsNullOrWhiteSpace(runIsolation.Toolchain)
            || PipelineIsolationHelpers.ValidateDefinition("Run", runIsolation) is not null)
            return null;
        return DescribeWait($"System stage '{systemStageName}'", server, restart, nowUtc);
    }

    private static string? DescribeWait(string subject, Server server, AgentRestartInfo? restart, DateTime nowUtc)
    {
        if (server.DockerAvailable || restart is null)
            return null;
        var sinceRestart = nowUtc - restart.ReportedAtUtc;
        if (sinceRestart < TimeSpan.Zero || sinceRestart > Window)
            return null;
        return $"{subject} waits for Docker on runner '{server.Name}': its agent restarted at " +
               $"{restart.ReportedAtUtc:yyyy-MM-dd HH:mm:ss} UTC (host rebooted: {restart.HostRebootedText}) and has not " +
               $"reported Docker yet; the stage is refused if Docker is still missing {Window.TotalMinutes:0} minutes after the restart.";
    }
}
