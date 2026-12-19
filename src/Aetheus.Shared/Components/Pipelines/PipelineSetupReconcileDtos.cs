// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Shared.Components.Pipelines;

/// <summary>
/// The body of <c>POST api/pipelines/setup/reconcile</c>: the setup wizard run again on a project that already holds a
/// pipeline it generated (the candidate, the nightly). Each target says what the new choices ask of that pipeline; the server
/// merges it into the pipeline's own definition, keeping every other key, and saves it as the pipeline editor does.
/// </summary>
public sealed record PipelineSetupReconcileRequest
{
    [Range(1, int.MaxValue)]
    public int ProjectId { get; init; }

    /// <summary>True answers what would be changed and writes nothing (the wizard's summary).</summary>
    public bool DryRun { get; init; }

    [MaxLength(20)]
    public List<PipelineSetupReconcileTarget> Targets { get; init; } = [];
}

/// <summary>What the wizard's choices ask of one pipeline the project already holds.</summary>
public sealed record PipelineSetupReconcileTarget
{
    /// <summary>The pipeline's name in the project (the wizard's prefix and the role's suffix).</summary>
    [Required, StringLength(200, MinimumLength = 1)]
    public string PipelineName { get; init; } = string.Empty;

    /// <summary>The template the wizard generates this pipeline from. A pipeline that extends another template is not the
    /// wizard's, and is left alone.</summary>
    [Required, StringLength(200, MinimumLength = 1)]
    public string TemplateName { get; init; } = string.Empty;

    /// <summary>The <c>*_ENABLED</c> variables the choices switch on; each is set to <c>true</c> when it is not already. One
    /// the choices leave off is never listed, so it is never switched off.</summary>
    [MaxLength(20)]
    [MaxItemStringLength(100)]
    public List<string> EnabledFlags { get; init; } = [];

    /// <summary>The pipeline-name variables of the roles that now exist; each is written only when the pipeline has no value
    /// for it, so a name the user typed stays.</summary>
    [MaxLength(30)]
    public List<PipelineSetupReconcileVariable> Variables { get; init; } = [];

    /// <summary>The deployment pipeline the candidate starts when it succeeds (<c>on_success:</c>, <c>release: latest</c>);
    /// null asks for none. Added only when the pipeline's <c>on_success:</c> holds no entry for it yet.</summary>
    [StringLength(200)]
    public string? DeployAfterSuccess { get; init; }

    /// <summary>R-24: the pipeline is a deployment (deploy-prod) or a fast release generated before 2026-11-22, whose YAML may
    /// still declare the <c>deployServer</c> choice with the server name as default. True asks for that choice to be taken out of
    /// the YAML (committed to the project's source repository, which may be public) and for the server it named to be recorded
    /// in the project's library <c>&lt;slug&gt;.prod</c> (<c>DEPLOY_SERVER</c>), where a launch reads it.</summary>
    public bool MoveDeployServerToLibrary { get; init; }

    /// <summary>R-24: the server the user picked in the wizard; it is recorded instead of the one the old definition named, and
    /// it is the only one that replaces a non-empty <c>DEPLOY_SERVER</c> the library already holds. Null when none is picked.</summary>
    [StringLength(200)]
    public string? DeployServer { get; init; }
}

/// <summary>A variable of the pipeline to write when it holds none.</summary>
public sealed record PipelineSetupReconcileVariable
{
    [Required, StringLength(100, MinimumLength = 1)]
    public string Name { get; init; } = string.Empty;

    [Required, StringLength(200, MinimumLength = 1)]
    public string Value { get; init; } = string.Empty;
}

/// <summary>What happened to one target.</summary>
public enum PipelineSetupReconcileOutcome
{
    /// <summary>The definition was merged and saved (or would be, on a dry run).</summary>
    Updated,
    /// <summary>The pipeline already says what the choices ask: nothing to write.</summary>
    Unchanged,
    /// <summary>The pipeline is kept as it is, for <see cref="PipelineSetupReconcileItemDto.SkipReason"/>.</summary>
    Skipped
}

/// <summary>Why a pipeline is kept as it is.</summary>
public enum PipelineSetupReconcileSkipReason
{
    /// <summary>The project holds no pipeline of that name.</summary>
    NotFound,
    /// <summary>The pipeline extends another template than the one the wizard generates it from.</summary>
    OtherTemplate,
    /// <summary>The definition is written in a layout the merge does not keep (see the detail), so nothing is guessed.</summary>
    UnsupportedLayout,
    /// <summary>The save was refused (validation, a repository change not seen, a conflict); see the detail.</summary>
    Refused,
    /// <summary>The caller may not change that pipeline.</summary>
    Forbidden,
    /// <summary>R-24: the server choice would leave the YAML but the project has no library <c>&lt;slug&gt;.prod</c> to record
    /// it in, so the definition is kept as it is.</summary>
    NoProductionLibrary
}

/// <summary>The kind of one change made to a pipeline's definition.</summary>
public enum PipelineSetupReconcileChangeKind
{
    /// <summary>An <c>*_ENABLED</c> variable set to <c>true</c>.</summary>
    EnableFlag,
    /// <summary>A pipeline-name variable written.</summary>
    SetVariable,
    /// <summary>An <c>on_success:</c> entry added for the deployment pipeline.</summary>
    AddOnSuccess,
    /// <summary>R-24: the <c>deployServer</c> choice taken out of the YAML; the value is the server it named (null when none).</summary>
    RemoveServerChoice,
    /// <summary>R-24: <c>DEPLOY_SERVER</c> written in the library <c>&lt;slug&gt;.prod</c>; the name is the library, the value
    /// the server.</summary>
    RecordServer,
    /// <summary>R-24: the library <c>&lt;slug&gt;.prod</c> already names another server in <c>DEPLOY_SERVER</c>, kept as it is
    /// (no server was picked in the wizard to replace it); the name is the library, the value the server kept.</summary>
    KeepRecordedServer
}

/// <summary>One change: the variable and its value, or the pipeline an <c>on_success:</c> entry names.</summary>
public sealed record PipelineSetupReconcileChangeDto
{
    public PipelineSetupReconcileChangeKind Kind { get; init; }

    [Required, StringLength(200, MinimumLength = 1)]
    public string Name { get; init; } = string.Empty;

    [StringLength(200)]
    public string? Value { get; init; }
}

public sealed record PipelineSetupReconcileItemDto
{
    [Required, StringLength(200, MinimumLength = 1)]
    public string PipelineName { get; init; } = string.Empty;

    public PipelineSetupReconcileOutcome Outcome { get; init; }

    public PipelineSetupReconcileSkipReason? SkipReason { get; init; }

    /// <summary>The server's own words for <see cref="PipelineSetupReconcileSkipReason.UnsupportedLayout"/> and
    /// <see cref="PipelineSetupReconcileSkipReason.Refused"/>.</summary>
    [StringLength(2000)]
    public string? Detail { get; init; }

    [MaxLength(60)]
    public List<PipelineSetupReconcileChangeDto> Changes { get; init; } = [];
}

public sealed record PipelineSetupReconcileResultDto
{
    [MaxLength(20)]
    public List<PipelineSetupReconcileItemDto> Items { get; init; } = [];
}
