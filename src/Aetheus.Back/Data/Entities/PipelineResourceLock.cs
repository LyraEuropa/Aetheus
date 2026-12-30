// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Back.Data.Entities;

/// <summary>The resource key is unique so only one active run can hold an environment lock
/// (ADR-049). Terminal holders do not block new owners even if their rows remain.</summary>
public class PipelineResourceLock
{
    [MaxLength(MaxKeyLength)]
    public string Key { get; set; } = string.Empty;

    public int PipelineRunId { get; set; }

    public DateTime AcquiredAt { get; set; }

    public PipelineRun PipelineRun { get; set; } = null!;

    public const int MaxKeyLength = 200;

    /// <summary>The key of an environment lock: this prefix, then the environment's id.</summary>
    public const string EnvironmentKeyPrefix = "environment:";

    /// <summary>The key of the production of a project without a production environment: this prefix, then the project's id.</summary>
    public const string ProductionKeyPrefix = "production:project:";
}
