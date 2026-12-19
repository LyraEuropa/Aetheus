// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Docker;

/// <summary>
/// The short-lived cache of one server's Docker inventory (containers, images, compose stacks, networks,
/// volumes) served by <see cref="CachedDockerService"/>. Whoever stores a newer inventory for a server (the
/// heartbeat ingestion, an action made through the back) drops that server's entries, so the next read
/// returns what was just stored instead of a list up to one cache duration old.
/// </summary>
public interface IDockerInventoryCache
{
    /// <summary>Drops every cached Docker inventory entry of <paramref name="serverId"/>.</summary>
    void Invalidate(int serverId);
}
