// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Services.DomainEvents;

namespace Aetheus.Back.Components.Servers.Events;

/// <summary>O-36: dpkg was left half-done on a server (an interrupted run, packages <c>dpkg --audit</c> reports), as its
/// agent's reading or its refusal of the reboot order says, so the scheduled reboot of the night was not done. Raised by
/// the reboot scheduler when it skips that night; an administrator must run <c>dpkg --configure -a</c> on the host. With
/// <paramref name="StateUnknown"/>, the agent could not read the host's package state until the postponement ran out (an
/// unknown state is never a clean one): the night was skipped as well, and an administrator must see why the reading
/// fails (the message says which one).</summary>
public sealed record HostPackagesInterruptedEvent(
    int ServerId,
    string ServerName,
    DateTime Occurrence,
    string Message,
    DateTime DetectedAt,
    bool StateUnknown = false) : IDomainEvent;
