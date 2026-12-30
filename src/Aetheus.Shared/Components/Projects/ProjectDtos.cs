// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Shared.Components.Projects;

public sealed record ProjectDto
{
    public int Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string? RepositoryUrl { get; init; }
    public int? InternalRepositoryId { get; init; }
    public string? DefaultBranch { get; init; }
    public ProjectStatus Status { get; init; }

    /// <summary>Recette R-51 (ADR-058): set while the project is deleted but something it deployed is still on a
    /// server (« Suppression à terminer »): unusable until its cleanup is relaunched to the end.</summary>
    public DateTime? DeletionRequestedAt { get; init; }

    /// <summary>Recette R-74 (ADR-058): set while the deletion the user confirmed runs in the background
    /// (« Suppression en cours »): the project can no longer be opened nor changed. Cleared when the deletion fails
    /// (<see cref="DeletionFailure"/> then says why) or ends on « Suppression à terminer »; the project is gone otherwise.</summary>
    public DateTime? DeletionStartedAt { get; init; }

    /// <summary>Recette R-74: why the last background deletion of the project failed; null when it did not.</summary>
    public string? DeletionFailure { get; init; }

    public List<string> Tags { get; init; } = [];
    public int PipelineCount { get; init; }
    public int OrganizationId { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }

    /// <summary>Status of the selected root pipeline run, excluding runs triggered by another run
    /// step; null when the project has never run.</summary>
    public PipelineStatus? LastRunStatus { get; init; }
    public DateTime? LastRunAt { get; init; }
    public int? LastRunId { get; init; }
    /// <summary>R-8: that run's number within its pipeline.</summary>
    public int? LastRunNumber { get; init; }
    public string? LastRunName { get; init; }

    /// <summary>Indicates the selected root run is still Running, taking precedence over a newer
    /// completed run.</summary>
    public bool LastRunIsActive { get; init; }

    /// <summary>The step the active run is on, as "stage · step"; null when the run is not active.</summary>
    public string? LastRunCurrentStep { get; init; }

    /// <summary>The project's grade, its "Note build" (R-29): the grade of its latest finished graded run (any
    /// pipeline, a nightly included), lowered by its open findings. Null when no run was graded yet. The sealed verdict
    /// of the deployed release is the "Note déployée", carried by the project detail.</summary>
    public AnalysisGrade? LatestGateGrade { get; init; }

    /// <summary>The one grade the dashboard project table shows: the sealed grade of the deployed release when it has
    /// one, else the sealed grade of the newest candidate release, else the build grade (<see cref="LatestGateGrade"/>).
    /// Null when none of the three exists (never a made-up letter); <see cref="LatestGradeSource"/> says which one it is.
    /// Filled by the project list only.</summary>
    public AnalysisGrade? LatestGrade { get; init; }

    /// <summary>Which grade <see cref="LatestGrade"/> is; null exactly when <see cref="LatestGrade"/> is null.</summary>
    public ProjectGradeSource? LatestGradeSource { get; init; }

    /// <summary>Most recent git activity for the project: the latest of the internal repository's
    /// last push and any external connection's last sync. Null when the project has no git.
    /// Drives the "last git update" chip on the projects list.</summary>
    public DateTime? LastGitUpdateAt { get; init; }

    /// <summary>The package a library project publishes on nuget.org; null for every other project. When set, its version
    /// is the project's version.</summary>
    public ProjectNuGetPackageDto? NuGetPackage { get; init; }

    /// <summary>The version of the release deployed in production ("1.8.0"), read from the deployed release; null when
    /// no release is deployed or its version is unknown (never a made-up value).</summary>
    [StringLength(100)] public string? DeployedVersion { get; init; }

    /// <summary>When the deployed release was published (UTC); null when no release is deployed.</summary>
    public DateTime? DeployedVersionAt { get; init; }

    /// <summary>The version of the project's newest candidate ("1.9.0"), a built release no deployment has taken yet. Set only
    /// for a project never deployed (<see cref="DeployedVersion"/> is null then); null otherwise.</summary>
    [StringLength(100)] public string? CandidateVersion { get; init; }

    /// <summary>When the candidate was published (UTC); null when there is no candidate version.</summary>
    public DateTime? CandidateVersionAt { get; init; }

    /// <summary>Most recent first-class commit observed for the project. The id deep-links to the
    /// commit detail while the SHA/message/date keep the project tile useful without another call.</summary>
    public int? LastCommitId { get; init; }
    public string? LastCommitSha { get; init; }
    public string? LastCommitMessage { get; init; }
    public DateTime? LastCommitAt { get; init; }

    /// <summary>Availability aggregated from enabled production monitored apps. Unavailable means
    /// no production monitor exists or its current state is unknown.</summary>
    public ProjectProductionStatus ProductionStatus { get; init; } = ProjectProductionStatus.Unavailable;

    /// <summary>Active analytics sessions seen in the last five minutes across production apps.
    /// Null means web analytics is not available; zero is a measured absence of active sessions only when
    /// <see cref="OnlineUserState"/> is <see cref="OnlineAudienceState.Measured"/>.</summary>
    public int? OnlineUserCount { get; init; }

    /// <summary>R-13/R-23: whether <see cref="OnlineUserCount"/> was measured, is waiting for data (nothing
    /// ingested in the window), or is unavailable (web analytics not enabled).</summary>
    public OnlineAudienceState OnlineUserState { get; init; } = OnlineAudienceState.Unavailable;

    /// <summary>R-23: when web analytics last ingested an event for the production apps (UTC); null when it never did.
    /// Told next to a <see cref="OnlineAudienceState.Waiting"/> counter so the wait has a starting point.</summary>
    public DateTime? OnlineUserLastEventAt { get; init; }
}

public sealed record ProjectDetailDto
{
    public int Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    /// <summary>The external address the project was declared with; null for a project whose source is an internal
    /// repository (the wizard creates one): that link is <see cref="InternalRepositoryId"/>.</summary>
    public string? RepositoryUrl { get; init; }

    /// <summary>R-25: the project's own internal repository, the one its CI clones; null when it has none.</summary>
    public int? InternalRepositoryId { get; init; }
    public string? DefaultBranch { get; init; }
    public ProjectStatus Status { get; init; }

    /// <summary>Recette R-51 (ADR-058): set while the project is deleted but something it deployed is still on a
    /// server (« Suppression à terminer »): unusable until its cleanup is relaunched to the end.</summary>
    public DateTime? DeletionRequestedAt { get; init; }

    /// <summary>Recette R-74 (ADR-058): set while the deletion the user confirmed runs in the background
    /// (« Suppression en cours »): the project can no longer be opened nor changed. Cleared when the deletion fails
    /// (<see cref="DeletionFailure"/> then says why) or ends on « Suppression à terminer »; the project is gone otherwise.</summary>
    public DateTime? DeletionStartedAt { get; init; }

    /// <summary>Recette R-74: why the last background deletion of the project failed; null when it did not.</summary>
    public string? DeletionFailure { get; init; }

    public List<string> Tags { get; init; } = [];
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }

    /// <summary>The "Note build" (R-29): the grade of the project's latest finished graded run (any pipeline, a
    /// nightly included), lowered by its open findings. Null when no run was graded yet.</summary>
    public AnalysisGrade? LatestGateGrade { get; init; }

    /// <summary>The run of the build grade (<see cref="LatestGateGrade"/>), to open on its Gate tab.</summary>
    public int? LatestGateGradeRunId { get; init; }
    /// <summary>R-8: that run's number within its pipeline.</summary>
    public int? LatestGateGradeRunNumber { get; init; }

    /// <summary>The pipeline of <see cref="LatestGateGradeRunId"/>.</summary>
    public int? LatestGateGradePipelineId { get; init; }
    [StringLength(200)] public string? LatestGateGradePipelineName { get; init; }

    /// <summary>Why <see cref="LatestGateGrade"/> is below A (R-24); empty for an A or a grade without letter.</summary>
    public IReadOnlyList<AnalysisGradeReasonDto> LatestGateGradeReasons { get; init; } = [];

    /// <summary>The "Note déployée" (R-12, R-20, R-29): the sealed assurance verdict of the release deployed in
    /// production (F when its seal refused it), the run that sealed it and, below A, its reasons. Null when the
    /// project has no grade at all.</summary>
    public AnalysisQualificationDto? DeployedGradeQualification { get; init; }

    /// <summary>The pipeline of the run that sealed the deployed grade (<see cref="AnalysisQualificationDto.PipelineRunId"/>).</summary>
    public int? DeployedGradePipelineId { get; init; }
    [StringLength(200)] public string? DeployedGradePipelineName { get; init; }

    /// <summary>Most recent git activity (internal last push / external last sync); null when the
    /// project has no git. Shown in the overview "Repository" card.</summary>
    public DateTime? LastGitUpdateAt { get; init; }

    /// <summary>R-29: the address (application, and API when it answers elsewhere) deployed by the project's latest successful
    /// production deployment run. Null when no run deployed to production: nothing is shown then.</summary>
    public PipelineRunDeployedAddressDto? ProductionAddress { get; init; }

    /// <summary>The version of the release deployed in production ("1.8.0"); null when no release is deployed or its
    /// version is unknown.</summary>
    [StringLength(100)] public string? DeployedVersion { get; init; }

    /// <summary>The version of the newest published release of a project never deployed (a desktop application publishes its
    /// release and no deployment takes it); null as soon as a release was deployed.</summary>
    [StringLength(100)] public string? CandidateVersion { get; init; }

    /// <summary>The package a library project publishes on nuget.org; null for every other project.</summary>
    public ProjectNuGetPackageDto? NuGetPackage { get; init; }

    public List<PipelineDto> Pipelines { get; init; } = [];

    // S-FEAT-15 / S-FEAT-16: per-project overrides (null = use the global / built-in default).
    public int? ArtifactRetentionDays { get; init; }
    public int? ArtifactLatestRetentionDays { get; init; }
    public string? ReleaseNumberingPattern { get; init; }

    /// <summary>R-13: the project follows the expand/contract model for its database (its migration gate is on): the overview
    /// shows the expand/contract tracking tab even before an environment and a database are declared.</summary>
    public bool MigrationGateEnabled { get; init; }

    // S-TECH-N8R3: per-section counts so the project detail can render enriched section tiles
    // (Servers / Releases / Vaults / Libraries / Environments) without N extra round-trips.
    public int ServerCount { get; init; }

    /// <summary>Counts distinct environment-linked servers separately from <see
    /// cref="ServerCount"/>, which represents the Servers section rows. Either count can satisfy
    /// onboarding.</summary>
    public int EnvironmentServerCount { get; init; }

    public int ReleaseCount { get; init; }
    public int VaultCount { get; init; }
    public int LibraryCount { get; init; }
    public int EnvironmentCount { get; init; }
}

public abstract record ProjectRequest
{
    [Required]
    [StringLength(100)]
    public string Name { get; init; } = string.Empty;

    [StringLength(500)]
    public string Description { get; init; } = string.Empty;

    [StringLength(500)]
    [HttpsUrl]
    public string? RepositoryUrl { get; init; }

    [StringLength(100)]
    public string? DefaultBranch { get; init; }

    [MaxLength(20)]
    [MaxItemStringLength(50)]
    public List<string> Tags { get; init; } = [];

    [Range(1, 3650)]
    public int? ArtifactRetentionDays { get; init; }

    [Range(1, 3650)]
    public int? ArtifactLatestRetentionDays { get; init; }

    [StringLength(100)]
    public string? ReleaseNumberingPattern { get; init; }

}

public sealed record CreateProjectRequest : ProjectRequest
{
    /// <summary>Organization that owns the new project. Optional: when
    /// omitted, the one chosen for the site, else the only one possible; with several, the request is refused.</summary>
    [Range(1, int.MaxValue)]
    public int? OrganizationId { get; init; }
}

public sealed record UpdateProjectRequest : ProjectRequest
{
    public ProjectStatus Status { get; init; }
}

/// <summary>R-31: the branch the pipeline setup wizard chose, written to the project's default branch beside the
/// <c>source_branch:</c> of the pipelines it created.</summary>
public sealed record SetProjectDefaultBranchRequest
{
    [Required]
    [StringLength(100, MinimumLength = 1)]
    public string Branch { get; init; } = string.Empty;
}

/// <summary>R-13: turns the project's expand/contract model (its migration gate) on or off, from the pipeline setup wizard or the
/// project's settings.</summary>
public sealed record SetProjectMigrationGateRequest
{
    public bool Enabled { get; init; }
}

public sealed record ProjectActivityDto
{
    public string Type { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string? Status { get; init; }
    public DateTime Timestamp { get; init; }
    public string? Icon { get; init; }
}
