// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Servers;

/// <summary>ORG25-3: moves a server to another organization. The agent keeps its token and runs on; the callers enforce the
/// global administrator role.</summary>
public interface IServerMoveService
{
    /// <summary>What the move would meet; null when the server or the organization does not exist.</summary>
    Task<ServerMovePreviewDto?> PreviewAsync(int serverId, int organizationId, CancellationToken ct = default);

    /// <summary>Moves the server. False when the server or the organization does not exist; a
    /// <see cref="ConflictException"/> with a code of <see cref="ServerMoveRefusalCodes"/> when it cannot be moved.</summary>
    Task<bool> MoveAsync(int serverId, int organizationId, string actorUsername, CancellationToken ct = default);
}
