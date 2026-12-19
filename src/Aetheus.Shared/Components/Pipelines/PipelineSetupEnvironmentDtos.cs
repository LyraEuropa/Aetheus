// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Aetheus.Shared.Components.Pipelines;

/// <summary>User decision 2026-12-11: the production environment the setup wizard gives the project whose production
/// deployment it creates, with the production server it chose.</summary>
public sealed record PipelineSetupEnvironmentRequest
{
    [Range(1, int.MaxValue)]
    public int ProjectId { get; init; }

    /// <summary>The production server, by the name it has in the project (the one the production setup recorded).</summary>
    [Required]
    [StringLength(200)]
    public string Server { get; init; } = string.Empty;
}

/// <summary>What became of the project's production environment.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PipelineSetupEnvironmentOutcome>))]
public enum PipelineSetupEnvironmentOutcome
{
    /// <summary>The project had none: it was created with the production server.</summary>
    Created,

    /// <summary>The project already had one that holds the production server: it is kept as it is.</summary>
    Reused,

    /// <summary>The project already had one that does not hold the production server: it is kept as it is, and the
    /// deployment is not bound to it (its stages would run on the environment's servers, not on the one chosen).</summary>
    NotBound
}

public sealed record PipelineSetupEnvironmentResultDto
{
    /// <summary>The environment's name (<c>prod</c> when created).</summary>
    public string Name { get; init; } = string.Empty;

    public PipelineSetupEnvironmentOutcome Outcome { get; init; }

    /// <summary>The deployment pipeline goes through this environment (its <c>deployEnvironment</c> parameter).</summary>
    public bool Bound => Outcome is PipelineSetupEnvironmentOutcome.Created or PipelineSetupEnvironmentOutcome.Reused;
}
