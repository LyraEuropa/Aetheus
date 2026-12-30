// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Servers;

/// <summary>ORG25-3: moves a server, active or retired, from one organization to another.</summary>
public interface IServerMoveRepository
{
    /// <summary>The server with its organization, active or retired; null for the row a former move left behind
    /// (<see cref="Server.MovedAway"/>).</summary>
    Task<Server?> FindAsync(int serverId, CancellationToken ct = default);

    Task<string?> FindOrganizationNameAsync(int organizationId, CancellationToken ct = default);

    Task<int> CountTasksAsync(int serverId, CancellationToken ct = default);

    /// <summary>Everything that would link the server to an organization other than <paramref name="targetOrganizationId"/>,
    /// or that is running on it.</summary>
    Task<List<ServerMoveBlockerDto>> GetBlockersAsync(Server server, int targetOrganizationId, CancellationToken ct = default);

    /// <summary>Moves the server in one transaction that holds its row from the start: the blockers are read again under that
    /// lock, and of two moves at the same time the second finds the server gone. Its history stays, on a row of its own.</summary>
    Task<ServerMoveOutcome> MoveAsync(Server server, int targetOrganizationId, DateTime movedAt, CancellationToken ct = default);
}

/// <summary>How a move ended.</summary>
public enum ServerMoveOutcome
{
    Moved,
    AlreadyMoved,
    InUse
}
