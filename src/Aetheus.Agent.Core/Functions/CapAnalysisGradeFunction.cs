// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Agent.Core.Functions;

/// <summary>
/// The <c>cap-analysis-grade</c> function (user decision 2026-12-21). A gate that could not run one of its checks, the
/// desktop .NET runtime check of a security whose Windows CI was skipped for lack of a Windows agent, publishes at best the
/// cap instead of failing or claiming the check passed: the worse of the gate's grade and the cap goes out under the named
/// variable (the gate's own <c>ANALYSIS_SECURITY_GRADE</c>, which the candidate's trigger step hands up), and the reason is
/// logged and published as <c>ANALYSIS_GRADE_CAP_REASON</c>. The gate's evaluation stored its own, uncapped grade, so the
/// reason is also a warning of the run (<c>RUN_WARNING</c>, named by <c>RUN_WARNING_CODE</c> for a <see cref="GradeCapReasons"/>
/// code): the run itself says which check it did not do. A grade already worse than the cap is published unchanged, and
/// anything that is not a grade A to F is published as <c>none</c>: a cap never improves a grade and never invents one.
/// </summary>
public sealed class CapAnalysisGradeFunction : IPipelineFunction
{
    private const string GradeScale = "ABCDEF";

    public string Name => PipelineFunctionCatalog.CapAnalysisGrade.Name;

    public async Task<PipelineFunctionResult> ExecuteAsync(PipelineFunctionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var variable = context.Parameters.GetValueOrDefault("variable")?.Trim() ?? string.Empty;
        // The grade defaults to the run variable the step publishes again: the gate's own grade, an output of an earlier stage.
        var grade = (variable.Length == 0 ? null : FunctionShell.Input(context, "grade", variable))?.Trim() ?? string.Empty;
        var cap = context.Parameters.GetValueOrDefault("cap")?.Trim() ?? string.Empty;
        var reason = context.Parameters.GetValueOrDefault("reason")?.Trim() ?? string.Empty;
        if (!IsGrade(cap))
            return PipelineFunctionResult.Failure($"The cap '{cap}' is not an assurance grade (A to F).");
        if (reason.Length == 0)
            return PipelineFunctionResult.Failure("A capped grade needs its reason (parameter reason).");

        var why = GradeCapReasons.Describe(reason);
        string published;
        if (!IsGrade(grade))
        {
            // An ungraded gate (none), or a grade the gate never published (an unresolved reference): no grade is claimed.
            published = "none";
            await context.Log($"No grade to cap ('{grade}'): none is published. Cap {cap} not applied: {why}")
                .ConfigureAwait(false);
        }
        else
        {
            published = GradeScale.IndexOf(grade, StringComparison.Ordinal) >= GradeScale.IndexOf(cap, StringComparison.Ordinal)
                ? grade
                : cap;
            await context.Log(published == grade && grade != cap
                    ? $"Grade {grade} is already worse than the cap {cap}: published unchanged. Reason of the cap: {why}"
                    : $"Grade {grade} capped at {published}: {why}")
                .ConfigureAwait(false);
        }

        context.SetOutput(variable, published);
        context.SetOutput("ANALYSIS_GRADE_CAP_REASON", reason);
        context.SetOutput("RUN_WARNING", $"The grade handed on by this run is {cap} at best: {why}.");
        context.SetOutput("RUN_WARNING_CODE", GradeCapReasons.WarningName(reason));
        return PipelineFunctionResult.Success();
    }

    /// <summary>Exactly one capital letter A to F.</summary>
    private static bool IsGrade(string? value) =>
        value is { Length: 1 } && GradeScale.Contains(value[0], StringComparison.Ordinal);
}
