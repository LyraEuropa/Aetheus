// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Servers;

/// <summary>What keeps a server in its organization (ORG25-3). The front names each kind through the resource
/// <c>ServerMoveBlocker_{Kind}</c>.</summary>
public enum ServerMoveBlockerKind
{
    Project = 0,
    Environment = 1,
    AgentPool = 2,
    Pipeline = 3,
    Vault = 4,
    VariableLibrary = 5,
    BackupPolicy = 6,
    MonitoredApp = 7,
    AiTask = 8,
    PortReservation = 9,
    Role = 10,

    /// <summary>A task that has not ended runs, or waits to run, on the server.</summary>
    RunningTask = 11,

    /// <summary>The agent is being updated.</summary>
    AgentUpdate = 12,

    /// <summary>The other organization already has an active server for the same machine.</summary>
    SameMachine = 13,

    /// <summary>The other organization has a retired server for the same machine: deleting it permanently loses its
    /// history, reinstalling the agent there brings it back.</summary>
    SameMachineRetired = 14
}
