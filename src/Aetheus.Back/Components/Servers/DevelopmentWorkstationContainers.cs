// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Servers;

/// <summary>
/// User decision 2026-12-11 (option 1): on a server an admin declared a development workstation
/// (<see cref="Server.DevelopmentWorkstation"/>), the Testcontainers reaper of the test suites people run there by hand
/// is explained like the one a pipeline task starts (R-33). The agent alone can read the identity marks (exact
/// <c>testcontainers/ryuk</c> image, Testcontainers label, <c>testcontainers-ryuk-{session}</c> name, the image's own
/// process) and reports them as <see cref="DockerContainerDto.TestcontainersReaperIdentity"/>, only for a container
/// created less than six hours ago, so a long-lived look-alike falls back to the alert; this class only adds the
/// server's declaration, which the back owns. The residual risk is described on <see cref="Server.DevelopmentWorkstation"/>. Applied to the heartbeat before anything reads it, so the stored
/// containers, the live broadcast and the risk alerts agree, and a change of the declaration changes the container
/// fingerprint at the next heartbeat. The role explains only Privileged and the Docker socket
/// (<see cref="DockerContainerSecurity.ExpectedRisks"/>): any other flag is still reported. A container with another
/// role, without the identity marks, not inspected, or on a server not declared, is left as the agent reported it.
/// </summary>
internal static class DevelopmentWorkstationContainers
{
    internal static ServerHeartbeatDto Explain(Server server, ServerHeartbeatDto heartbeat)
    {
        if (!server.DevelopmentWorkstation || !heartbeat.Docker.Containers.Exists(IsUnexplainedReaper))
            return heartbeat;
        var containers = heartbeat.Docker.Containers
            .Select(c => IsUnexplainedReaper(c) ? c with { AetheusRole = AetheusContainerRole.TestcontainersReaper } : c)
            .ToList();
        return heartbeat with { Docker = heartbeat.Docker with { Containers = containers } };
    }

    private static bool IsUnexplainedReaper(DockerContainerDto container) =>
        container.SecurityInspected
        && container.TestcontainersReaperIdentity
        && container.AetheusRole == AetheusContainerRole.None;
}
