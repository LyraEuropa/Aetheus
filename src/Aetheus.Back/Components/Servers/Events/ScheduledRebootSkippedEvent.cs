// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Services.DomainEvents;

namespace Aetheus.Back.Components.Servers.Events;

/// <summary>User decision of 2026-12-21: the scheduled reboot of a server was given up for this occurrence, because
/// something kept it from leaving until the end of its postponement. Raised by the reboot scheduler; the package reasons
/// that need a hand on the host have their own event (<see cref="HostPackagesInterruptedEvent"/>).</summary>
public sealed record ScheduledRebootSkippedEvent(
    int ServerId,
    string ServerName,
    DateTime Occurrence,
    RebootSkipReason Reason,
    string Message,
    DateTime DetectedAt) : IDomainEvent;
