// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Shared.Components.Projects;

/// <summary>
/// The read-only status of one project for external callers (<c>GET /api/projects/status</c> and
/// <c>GET /api/projects/{id}/status</c>), meant for a read-only personal access token. Every part the platform does
/// not know is null, never a made-up value: no deployed release gives a null <see cref="LastDeployment"/>, a project
/// never analysed a null <see cref="Findings"/>, a project the CVE watch never inventoried a null
/// <see cref="Vulnerabilities"/>. Holds no secret, variable value, vault content or server path.
/// </summary>
public sealed record ProjectStatusSnapshotDto
{
    public int Id { get; init; }
    [StringLength(200)] public string Name { get; init; } = string.Empty;

    /// <summary>The external https address the project was declared with, without any user information; null for a
    /// project whose source is an internal repository or whose address is not an absolute http(s) address.</summary>
    [StringLength(500)] public string? RepositoryUrl { get; init; }

    /// <summary>The release currently deployed and the run that deployed it; null when no release is deployed.</summary>
    public ProjectStatusDeploymentDto? LastDeployment { get; init; }

    /// <summary>The newest runs of the project's pipelines, newest first (child runs included). Empty when the
    /// project has no run.</summary>
    public IReadOnlyList<ProjectStatusRunDto> RecentRuns { get; init; } = [];

    /// <summary>Open analysis findings and the analysis grade; null when the project was never analysed.</summary>
    public ProjectStatusFindingsDto? Findings { get; init; }

    /// <summary>Open CVE of the vulnerability watch; null when the watch never inventoried the project.</summary>
    public ProjectStatusVulnerabilitiesDto? Vulnerabilities { get; init; }

    /// <summary>When this status was read (UTC).</summary>
    public DateTime GeneratedAt { get; init; }
}

/// <summary>The release deployed in production and the run that deployed it. The run fields are null when that run
/// is no longer kept (retention) or was never recorded on the release.</summary>
public sealed record ProjectStatusDeploymentDto
{
    [StringLength(200)] public string? PipelineName { get; init; }
    public int? RunId { get; init; }

    /// <summary>The number a person reads for the run (its build number); null with <see cref="RunId"/>.</summary>
    public int? RunNumber { get; init; }
    public PipelineStatus? Status { get; init; }
    public DateTime? StartedAt { get; init; }
    public DateTime? FinishedAt { get; init; }

    /// <summary>The commit the release was built from, else the deploying run's; null when neither recorded one.</summary>
    [StringLength(64)] public string? CommitSha { get; init; }

    /// <summary>The application version ("1.5.26") when the release run allocated one, else the release version;
    /// null when neither is known.</summary>
    [StringLength(100)] public string? Version { get; init; }
}

/// <summary>One run of a project pipeline.</summary>
public sealed record ProjectStatusRunDto
{
    public int RunId { get; init; }
    public int RunNumber { get; init; }
    [StringLength(200)] public string PipelineName { get; init; } = string.Empty;
    public PipelineStatus Status { get; init; }

    /// <summary><see cref="PipelineTriggerType.Downstream"/> when another run started this one; null otherwise,
    /// because the platform does not record whether a root run came from a person, a schedule or a webhook.</summary>
    public PipelineTriggerType? Trigger { get; init; }
    public DateTime StartedAt { get; init; }

    /// <summary>Null while the run has not ended.</summary>
    public DateTime? FinishedAt { get; init; }

    /// <summary>The commit the run checked out; null when it recorded none.</summary>
    [StringLength(64)] public string? CommitSha { get; init; }
}

/// <summary>The project's open analysis findings (pipeline scans and vulnerability watch alike) and its grade.</summary>
public sealed record ProjectStatusFindingsDto
{
    public int Critical { get; init; }
    public int High { get; init; }
    public int Medium { get; init; }
    public int Low { get; init; }

    /// <summary>Info findings and findings without a severity.</summary>
    public int Info { get; init; }

    /// <summary>The analysis grade the portfolio shows; null when the project has no graded run and no sealed
    /// verdict.</summary>
    public ProjectStatusGradeDto? Grade { get; init; }
}

/// <summary>The project grade, read from the same source as the analysis portfolio and the project list.</summary>
public sealed record ProjectStatusGradeDto
{
    /// <summary>The build grade: the latest finished graded run lowered by the open findings.</summary>
    public AnalysisGrade? OverallGrade { get; init; }

    /// <summary>The minimum grade the gate requires; null when the pipeline declares none.</summary>
    public AnalysisGrade? MinimumGrade { get; init; }

    /// <summary>The deployed grade: the sealed verdict of the release in production; null when there is none.</summary>
    public AnalysisGrade? DeployedGrade { get; init; }
    public AnalysisGradeCompleteness Completeness { get; init; }

    /// <summary>The domain that sets <see cref="OverallGrade"/>; null when the open findings set it instead (see
    /// <see cref="Reasons"/>) or the run names no domain.</summary>
    public AnalysisGradeDomain? LimitingDomain { get; init; }

    /// <summary>The grade of the project's open findings line (R-7: any critical is F, any high is D, else B up to 5
    /// findings and C from 6, A with none). It caps <see cref="OverallGrade"/>; null when the project has no grade
    /// composed from its findings.</summary>
    public AnalysisGrade? FindingsGrade { get; init; }

    /// <summary>Why <see cref="OverallGrade"/> is below A (R-24, R-94): the open findings when they set the letter,
    /// else the limiting domain, else the run's own grade. Empty when the grade is A or has no letter.</summary>
    public IReadOnlyList<AnalysisGradeReasonDto> Reasons { get; init; } = [];
    public DateTime? EvaluatedAt { get; init; }
    public IReadOnlyList<ProjectStatusDomainGradeDto> Domains { get; init; } = [];
}

/// <summary>The latest grade of one analysis domain.</summary>
public sealed record ProjectStatusDomainGradeDto
{
    public AnalysisGradeDomain Domain { get; init; }
    public AnalysisGrade? Grade { get; init; }
    public bool Required { get; init; }
    public AnalysisGradeCompleteness Completeness { get; init; }
    public DateTime? EvaluatedAt { get; init; }
}

/// <summary>The open CVE the vulnerability watch holds for the project, counted once per advisory.</summary>
public sealed record ProjectStatusVulnerabilitiesDto
{
    public int Total { get; init; }
    public int Critical { get; init; }
    public int High { get; init; }
    public int Medium { get; init; }
    public int Low { get; init; }

    /// <summary>The most severe open items (at most five): highest severity first, then the advisory id.</summary>
    public IReadOnlyList<ProjectStatusVulnerabilityDto> Top { get; init; } = [];
}

/// <summary>One open CVE on one package of the project.</summary>
public sealed record ProjectStatusVulnerabilityDto
{
    /// <summary>The advisory id as the watch knows it (GHSA, OSV or CVE id).</summary>
    [StringLength(200)] public string Id { get; init; } = string.Empty;

    /// <summary>The CVE id of the advisory; null when it has none.</summary>
    [StringLength(200)] public string? CveId { get; init; }
    [StringLength(100)] public string Ecosystem { get; init; } = string.Empty;
    [StringLength(500)] public string Package { get; init; } = string.Empty;
    public AnalysisSeverity Severity { get; init; }

    /// <summary>The first version that fixes it; null when no fix is known.</summary>
    [StringLength(200)] public string? FixedVersion { get; init; }
}
