// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Data.Entities;

public class AnalysisFinding
{
    public int Id { get; set; }
    public int OrganizationId { get; set; }
    public int ProjectId { get; set; }
    public string Fingerprint { get; set; } = string.Empty;
    public int FingerprintVersion { get; set; } = 1;
    public string RuleId { get; set; } = string.Empty;
    public AnalysisCategory Category { get; set; }
    public AnalysisSeverity Severity { get; set; }
    public AnalysisConfidence Confidence { get; set; }
    public string? Cwe { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? HelpUri { get; set; }
    public AnalysisFindingStatus Status { get; set; } = AnalysisFindingStatus.Open;
    public DateTime FirstSeenAt { get; set; }
    public DateTime LastSeenAt { get; set; }
    public DateTime? ResolvedAt { get; set; }
    /// <summary>The report that closed the finding: the analysis of its scanner that no longer reported it (or found
    /// nothing left to analyse). Cleared when the finding comes back or is decided again.</summary>
    public int? ResolvedByAnalysisReportId { get; set; }
    /// <summary>The run that closed the finding when no report did: a complete, successful run of the pipeline that
    /// produced it in which its scanner no longer ran (<see cref="AnalysisFindingResolution.ScannerNoLongerRun"/>).
    /// Cleared when the finding comes back or is decided again.</summary>
    public int? ResolvedByPipelineRunId { get; set; }
    /// <summary>Why an analysis closed the finding; null while it is not closed by an analysis.</summary>
    public AnalysisFindingResolution? Resolution { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public Organization Organization { get; set; } = null!;
    public Project Project { get; set; } = null!;
    public AnalysisReport? ResolvedByAnalysisReport { get; set; }
    public PipelineRun? ResolvedByPipelineRun { get; set; }
    public List<AnalysisFindingOccurrence> Occurrences { get; set; } = [];
    public List<AnalysisFindingDecision> Decisions { get; set; } = [];
}
