// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Servers;

/// <summary>The two ends of what an agent reports about its containers' security: the flags it sends apart join the
/// others on arrival, and what only the risk alert compares does not go on to the browsers.</summary>
internal static class ReportedContainerSecurity
{
    /// <summary>Moves <see cref="DockerContainerDto.ExtendedRisks"/> into <see cref="DockerContainerDto.Risks"/>, so the
    /// stored rows, the pages and the alerts read one set of flags.</summary>
    internal static ServerHeartbeatDto Merge(ServerHeartbeatDto heartbeat) =>
        heartbeat.Docker.Containers.Exists(c => c.ExtendedRisks != DockerContainerRisks.None)
            ? WithContainers(heartbeat, c => c with
            {
                Risks = c.Risks | c.ExtendedRisks,
                ExtendedRisks = DockerContainerRisks.None
            })
            : heartbeat;

    /// <summary>Removes the image identifier and the command hash: a container's command is not for every reader of the
    /// server, and a hash lets one check a guess.</summary>
    internal static ServerHeartbeatDto WithoutIdentity(ServerHeartbeatDto heartbeat) =>
        heartbeat.Docker.Containers.Exists(c => c.ImageId.Length > 0 || c.CommandHash.Length > 0)
            ? WithContainers(heartbeat, c => c with { ImageId = string.Empty, CommandHash = string.Empty })
            : heartbeat;

    private static ServerHeartbeatDto WithContainers(
        ServerHeartbeatDto heartbeat, Func<DockerContainerDto, DockerContainerDto> change) =>
        heartbeat with { Docker = heartbeat.Docker with { Containers = [.. heartbeat.Docker.Containers.Select(change)] } };
}
