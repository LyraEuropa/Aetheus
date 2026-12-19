// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Agent.Core.Services;

/// <summary>
/// The memory bound of the agent's dedicated Buildx builder (incident of 2026-11-27). Its BuildKit container
/// (<c>buildx_buildkit_&lt;builder&gt;0</c>) runs under the Docker daemon, outside the agent's systemd cgroup, so
/// the unit's MemoryMax does not reach it: it gets the same share of the host's memory as the agent's cgroup
/// (half of the total, with 2 GiB of swap at most), at creation and, for a builder that already exists, through
/// <c>docker update</c>, which changes the limit in place and keeps the build cache.
/// The builder's half and the agent cgroup's half (MemoryMax) never add up to the whole host on this agent's
/// own work: a BuildKit build and a host compile both hold the agent's single build lease
/// (<c>DockerStorageMaintenanceService._exclusiveGate</c>, a one-slot semaphore), which PollingService takes for
/// every Docker build command and every step of an <c>execution_role: build</c> stage (its
/// <c>isBuildWorkload</c>), and every .NET restore, build, test or publish of the repository's pipelines runs in
/// such a stage or inside the image build itself.
/// </summary>
internal static class BuildxBuilderMemoryBound
{
    internal const long SwapAllowanceMiB = 2048;
    private const long MiB = 1024 * 1024;

    /// <summary>The limit in MiB for a host of <paramref name="totalBytes"/>, or null when the total is unknown.</summary>
    internal static long? LimitMiB(long? totalBytes) =>
        totalBytes is > 0 ? totalBytes.Value / MiB / 2 : null;

    internal static string ContainerName(string builder) => $"buildx_buildkit_{builder}0";

    /// <summary>The <c>--driver-opt</c> arguments of <c>docker buildx create</c> for the limit.</summary>
    internal static IReadOnlyList<string> CreateArguments(long limitMiB) =>
    [
        "--driver-opt", string.Create(CultureInfo.InvariantCulture, $"memory={limitMiB}m"),
        "--driver-opt", string.Create(CultureInfo.InvariantCulture, $"memory-swap={limitMiB + SwapAllowanceMiB}m")
    ];

    /// <summary>Puts the limit on the builder's container when it exists with another one. A builder never
    /// started yet has no container: buildx creates it with the driver options given at creation.</summary>
    internal static async Task ApplyAsync(IShellRunner shell, string builder, long limitMiB, ILogger logger, CancellationToken ct)
    {
        var container = ContainerName(builder);
        var inspect = await shell.RunExecAsync(
            "docker", ["inspect", "--format", "{{.HostConfig.Memory}}", container], ct, TimeSpan.FromSeconds(30))
            .ConfigureAwait(false);
        if (inspect.ExitCode != 0)
            return;
        if (long.TryParse(inspect.StdOut.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var current)
            && current == limitMiB * MiB)
            return;

        var update = await shell.RunExecAsync(
            "docker",
            [
                "update",
                "--memory", string.Create(CultureInfo.InvariantCulture, $"{limitMiB}m"),
                "--memory-swap", string.Create(CultureInfo.InvariantCulture, $"{limitMiB + SwapAllowanceMiB}m"),
                container
            ],
            ct, TimeSpan.FromMinutes(1)).ConfigureAwait(false);
        if (update.ExitCode != 0)
        {
            logger.LogWarning(
                "Could not bound the memory of Buildx builder container {Container} to {Limit} MiB: {Error}",
                container, limitMiB, update.StdErr.Trim());
            return;
        }

        logger.LogInformation("Bounded the memory of Buildx builder container {Container} to {Limit} MiB", container, limitMiB);
    }
}
