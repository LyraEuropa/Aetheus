// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Inventory;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Services.DomainEvents;

namespace Aetheus.Back.Components.Releases;

/// <summary>
/// A release that goes live (or a rollback that reinstates one) changes the commit the inventory reads as
/// "what runs in production", so it asks for a new read of its project. Without it the release commit read
/// before the deployment kept its vulnerabilities open until the next daily pass found the inventory old
/// enough, up to two days after the fix was live.
/// </summary>
public sealed class ReleaseDeployedInventoryHandler(IReleaseRepository releases, IProjectInventoryTrigger trigger)
    : IDomainEventHandler<ReleaseDeployedEvent>
{
    public async Task HandleAsync(ReleaseDeployedEvent domainEvent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        var release = await releases.FindReleaseAsync(domainEvent.ReleaseId, ct).ConfigureAwait(false);
        if (release is not null) trigger.Request(release.ProjectId);
    }
}
