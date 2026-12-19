// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Projects;

/// <summary>The run a project grade comes from, then below A its reasons in plain words, shown right after the grade
/// badge (R-29, R-24). Used for both the "Note build" and the "Note déployée".</summary>
public partial class ProjectGradeCause
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    [Parameter] public AnalysisGrade? Grade { get; set; }
    [Parameter] public int ProjectId { get; set; }

    /// <summary>The run the grade comes from, to open on its Gate tab.</summary>
    [Parameter] public int? RunId { get; set; }

    /// <summary>That run's number within its pipeline, the one a person reads.</summary>
    [Parameter] public int? RunNumber { get; set; }

    /// <summary>The pipeline of that run; null when unknown (the run alone is then named).</summary>
    [Parameter] public string? PipelineName { get; set; }

    /// <summary>Why the grade is below A; shown only for a grade below A.</summary>
    [Parameter] public IReadOnlyList<AnalysisGradeReasonDto> Reasons { get; set; } = [];

    private bool HasRun => RunId is not null;

    private bool Lowered => Grade is { } grade && grade != AnalysisGrade.A;

    /// <summary>"Candidate #345": the pipeline name and the run number; the run alone when the pipeline is unknown.</summary>
    private string PipelineLabel
    {
        get
        {
            var number = (RunNumber ?? RunId)?.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return string.IsNullOrWhiteSpace(PipelineName) ? $"#{number}" : $"{PipelineName} #{number}";
        }
    }
}
