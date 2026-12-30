// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Servers;

/// <summary>
/// User decision 2026-12-21 (D21-27): the bounds of a server's concurrent pipeline runs
/// (<c>Server.MaxConcurrentPipelineRuns</c>), shared by the back's validation and the server page's field.
/// </summary>
public static class ServerPipelineConcurrency
{
    /// <summary>One run at a time: steps of independent runs never overlap on this machine.</summary>
    public const int Default = 1;

    /// <summary>The lowest limit: a runner always takes at least one run.</summary>
    public const int Minimum = 1;

    /// <summary>The highest limit, the same ceiling as the agent's own <c>MaxConcurrentTasks</c>.</summary>
    public const int Maximum = 10;
}
