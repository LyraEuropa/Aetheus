// SPDX-License-Identifier: EUPL-1.2
using Microsoft.Extensions.Caching.Memory;

namespace Aetheus.Back.Components.Docker;

/// <summary>The keys of a server's cached Docker inventory in <see cref="IMemoryCache"/>, and their removal.</summary>
public sealed class DockerInventoryCache(IMemoryCache cache) : IDockerInventoryCache
{
    internal static string ContainersKey(int serverId) => $"docker:containers:{serverId}";
    internal static string ImagesKey(int serverId) => $"docker:images:{serverId}";
    internal static string ComposeKey(int serverId) => $"docker:compose:{serverId}";
    internal static string NetworksKey(int serverId) => $"docker:networks:{serverId}";
    internal static string VolumesKey(int serverId) => $"docker:volumes:{serverId}";

    public void Invalidate(int serverId)
    {
        cache.Remove(ContainersKey(serverId));
        cache.Remove(ImagesKey(serverId));
        cache.Remove(ComposeKey(serverId));
        cache.Remove(NetworksKey(serverId));
        cache.Remove(VolumesKey(serverId));
    }
}
