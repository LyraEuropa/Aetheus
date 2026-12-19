// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Services.DomainEvents;

namespace Aetheus.Back.Components.Servers.Events;

/// <summary>A container of a production compose stack (its project ends in <c>-prod</c>) has stayed stopped
/// (<c>exited</c>, <c>dead</c>) or in a restart loop since <paramref name="DownSince"/>, for at least
/// <c>DockerContainerStoppedMonitor.MinimumDownTime</c> (<paramref name="State"/>: <c>Stopped</c> or <c>Restarting</c>).
/// Raised once per episode: the container must run again before it is raised anew.</summary>
public sealed record DockerContainerStoppedEvent(
    int ServerId,
    string ServerName,
    string ContainerName,
    string Project,
    string Image,
    string State,
    int? ExitCode,
    DateTime DownSince,
    string Severity,
    string Message,
    DateTime DetectedAt) : IDomainEvent;
