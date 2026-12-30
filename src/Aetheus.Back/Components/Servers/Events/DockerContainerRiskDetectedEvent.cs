// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Services.DomainEvents;

namespace Aetheus.Back.Components.Servers.Events;

/// <summary>A container was first seen with host-escape settings its Aetheus role does not explain, or
/// those settings, its image or its command changed (<paramref name="IsChange"/>). An unchanged state is not raised
/// again. <paramref name="ChangedParts"/> names what changed (<c>image</c>, <c>command</c>, <c>host access</c>, joined by
/// a comma), null when first seen. <paramref name="Identity"/> tells apart two containers of one name by their
/// image, command and host access; null when the agent does not report the first two.
/// <paramref name="DevelopmentWorkstation"/>: the server is declared one, so the risk is stored and notified in the
/// application, without mail or channel message.</summary>
public sealed record DockerContainerRiskDetectedEvent(
    int ServerId,
    string ServerName,
    string ContainerName,
    string Image,
    string Risks,
    string Severity,
    string Message,
    bool IsChange,
    DateTime DetectedAt,
    string? ChangedParts = null,
    string? Identity = null,
    bool DevelopmentWorkstation = false) : IDomainEvent;
