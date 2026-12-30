// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Agent.Core.Services;

/// <summary>What the host's own record says of a planned reboot occurrence.</summary>
public enum RebootOccurrenceState
{
    /// <summary>The reboot command was never run for it here.</summary>
    NotRun,

    /// <summary>The command was run for it and the host has started again since.</summary>
    Rebooted,

    /// <summary>The command was run for it and nothing shows that the host started again since.</summary>
    CommandRun,

    /// <summary>The record could not be read: whether the command was run is not known.</summary>
    Unreadable
}

/// <summary>
/// The last planned reboot this host ran, kept on its own disk. Aetheus never gives an order again once an agent took it, but it
/// knows that from its database: restored by hand from a copy older than the order, that database orders the same occurrence a
/// second time. The host remembers, and refuses.
/// </summary>
public interface IRebootOccurrenceJournal
{
    RebootOccurrenceState Read(DateTime occurrenceUtc);

    /// <summary>Written to the disk before the reboot command runs. False when it could not be: the reboot is then refused.</summary>
    bool TryRecord(DateTime occurrenceUtc);
}
