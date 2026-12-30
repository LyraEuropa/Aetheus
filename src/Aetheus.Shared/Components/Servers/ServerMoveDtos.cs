// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Shared.Components.Servers;

/// <summary>ORG25-3: the organization a server goes to.</summary>
public sealed record MoveServerRequest
{
    [Range(1, int.MaxValue)]
    public int OrganizationId { get; init; }
}

/// <summary>One thing that keeps the server where it is.</summary>
public sealed record ServerMoveBlockerDto
{
    public ServerMoveBlockerKind Kind { get; init; }

    [StringLength(500)]
    public string Name { get; init; } = string.Empty;

    /// <summary>The project it belongs to, when it has one.</summary>
    [StringLength(200)]
    public string? ProjectName { get; init; }
}

/// <summary>What a move to <see cref="OrganizationId"/> would meet: nothing in the way when <see cref="Blockers"/> is empty.</summary>
public sealed record ServerMovePreviewDto
{
    public int ServerId { get; init; }

    [StringLength(200)]
    public string ServerName { get; init; } = string.Empty;

    [StringLength(200)]
    public string CurrentOrganizationName { get; init; } = string.Empty;
    public int OrganizationId { get; init; }

    [StringLength(200)]
    public string OrganizationName { get; init; } = string.Empty;

    /// <summary>The finished tasks, which stay with the organization the server leaves.</summary>
    public int FinishedTasks { get; init; }

    /// <summary>The tags pipelines may choose this server by, empty when it runs no pipeline: those of the organization it
    /// leaves lose it, those of the other one gain it.</summary>
    public List<string> RunnerTags { get; init; } = [];
    public List<ServerMoveBlockerDto> Blockers { get; init; } = [];
}

/// <summary>Why a server was not moved (<see cref="Aetheus.Shared.Components.Shared.ApiError.Code"/>).</summary>
public static class ServerMoveRefusalCodes
{
    /// <summary>Something still uses it: the preview lists what.</summary>
    public const string InUse = "ServerMoveInUse";

    /// <summary>It left the organization it was in while the move was asked for.</summary>
    public const string AlreadyMoved = "ServerMoveAlreadyMoved";

    /// <summary>It is already in that organization.</summary>
    public const string SameOrganization = "ServerMoveSameOrganization";
}
