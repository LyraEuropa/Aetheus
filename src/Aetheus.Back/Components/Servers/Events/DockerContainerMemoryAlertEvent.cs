// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Services.DomainEvents;

namespace Aetheus.Back.Components.Servers.Events;

/// <summary>A container entered a memory state that needs a larger or a first limit: its usage reached
/// <c>DockerContainerMemoryMonitor.NearLimitPercent</c> of its limit, the kernel killed it at that limit, or it runs
/// without any limit (<paramref name="State"/>). A state that does not change is not raised again.</summary>
public sealed record DockerContainerMemoryAlertEvent(
    int ServerId,
    string ServerName,
    string ContainerName,
    string Image,
    string State,
    double UsageMb,
    double? LimitMb,
    string Severity,
    string Message,
    DateTime DetectedAt,
    int ContainerCount = 1) : IDomainEvent;
