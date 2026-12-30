// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Pipelines;

/// <summary>
/// The functions that grade a candidate from its gates and cap a gate's grade, out of <see cref="PipelineFunctionCatalog"/>
/// (which lists them in <see cref="PipelineFunctionCatalog.All"/>) to keep that file within the size budget.
/// </summary>
public static class PipelineGradeFunctions
{
    /// <summary>Recette R-23 (W8): the verdict of a candidate whose analyses are graded by their own Quality and
    /// Security pipelines (the wizard's candidate, <c>application-candidate@4</c>), from the grades those gates
    /// published (<c>ANALYSIS_QUALITY_GRADE</c>, <c>ANALYSIS_SECURITY_GRADE</c>, handed up by the trigger steps). The
    /// release step reads both outputs, so the release carries its grade and its deployability.</summary>
    public static readonly PipelineFunctionDescriptor GradeCandidateFromGates = new(
        "grade-candidate-from-gates",
        PipelineFunctionAccess.Build,
        "Publishes the worst grade of the Quality and Security gates that ran, and of the flaky tests the CI and QA named (none A, 1-10 B, 11-20 C, more F), as the candidate's assurance grade, and whether it reaches the deployment threshold. A gate that ran without a grade leaves the candidate ungraded (none) and not deployable; with no gate, both are none.",
        [
            new PipelineFunctionParameter("quality_enabled", Required: false, "false when the project has no Quality pipeline. Defaults to APPLICATION_QUALITY_ENABLED; any other value counts the gate."),
            new PipelineFunctionParameter("security_enabled", Required: false, "false when the project has no Security pipeline. Defaults to APPLICATION_SECURITY_ENABLED; any other value counts the gate."),
            new PipelineFunctionParameter("quality_grade", Required: false, "Grade of the Quality gate, A to F. Defaults to ANALYSIS_QUALITY_GRADE."),
            new PipelineFunctionParameter("security_grade", Required: false, "Grade of the Security gate, A to F. Defaults to ANALYSIS_SECURITY_GRADE."),
            new PipelineFunctionParameter("minimum_grade", Required: false, "Lowest grade a deployable candidate may have, A to F. Defaults to AETHEUS_DEPLOY_MINIMUM_GRADE, else E."),
            new PipelineFunctionParameter("flaky_tests", Required: false, "One-line list of the flaky tests to grade (A, B, +N more). Defaults to UNIT_TEST_FLAKY_TESTS and QA_CURRENT_INTEGRATION_FLAKY_TESTS, the lists the generic CI and QA publish; none counts no test."),
            new PipelineFunctionParameter("grade_cap", Required: false, "Best grade the candidate may have, A to F, for a part of the candidate that did not run (a Windows CI skipped for lack of agent). Given only by the step that caps, never read from a variable; empty caps nothing."),
            new PipelineFunctionParameter("grade_cap_reason", Required: false, "Why the grade is capped, logged with the grade: a known code (windows-ci-skipped-without-agent, windows-ci-declared-skipped, windows-ci-emptied-at-launch) or one line of text. Required with a cap.")
        ],
        ["CANDIDATE_ASSURANCE_GRADE", "CANDIDATE_DEPLOYABLE"]);

    /// <summary>Caps an analysis grade (user decision 2026-12-21): a gate that could not run one of its checks (the desktop
    /// runtime check of a security whose Windows CI was skipped for lack of agent) publishes at best the cap, with the reason
    /// in the log and as a warning of its run. A grade already worse than the cap is published unchanged; no grade is published
    /// as none.</summary>
    public static readonly PipelineFunctionDescriptor CapAnalysisGrade = new(
        "cap-analysis-grade",
        PipelineFunctionAccess.Build,
        "Publishes under the named variable the worse of a grade and a cap, with the reason in the log, as ANALYSIS_GRADE_CAP_REASON and as a warning of the run (RUN_WARNING, RUN_WARNING_CODE); anything that is not a grade A to F is published as none.",
        [
            new PipelineFunctionParameter("variable", Required: true, "Run variable to publish, upper snake case, for instance ANALYSIS_SECURITY_GRADE (the gate's own grade, replaced)."),
            new PipelineFunctionParameter("grade", Required: false, "The grade to cap. Defaults to the run variable named by variable (the gate's grade an earlier stage published)."),
            new PipelineFunctionParameter("cap", Required: true, "Best grade allowed, A to F."),
            new PipelineFunctionParameter("reason", Required: true, "Why the grade is capped: a known code (desktop-runtime-check-not-done) or one line of text.")
        ],
        ["ANALYSIS_GRADE_CAP_REASON", "RUN_WARNING", "RUN_WARNING_CODE"])
    {
        NamedOutputParameter = "variable"
    };
}
