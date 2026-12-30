// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Analysis;

/// <summary>A metric rule a report's metric does not cross, with the fingerprints its finding can be stored under: the
/// current one first, then those of the former separator forms of the module (N24-2).</summary>
public sealed record AnalysisUncrossedRule(
    IReadOnlyList<string> Fingerprints,
    AnalysisPolicyOperator? Operator,
    AnalysisMetric Metric)
{
    /// <summary>False when the rule compares with the previous measure and there is none on this system: it is not
    /// crossed for want of a comparison. An informational measure is never compared, so its old finding goes.</summary>
    public bool WasJudged =>
        Operator is not (AnalysisPolicyOperator.Degraded or AnalysisPolicyOperator.Changed)
        || (Operator == AnalysisPolicyOperator.Degraded && Metric.Direction == AnalysisMetricDirection.Informational)
        || Metric.BaselineValue.HasValue;
}

/// <summary>What becomes of the open findings of the metric rules a report does not cross.</summary>
/// <param name="Closed">Fixed: the measure is back inside the rule.</param>
/// <param name="KeptOpen">Not crossed here, but nothing shows it is fixed.</param>
public sealed record AnalysisThresholdDecision(
    IReadOnlyCollection<string> Closed,
    IReadOnlyCollection<string> KeptOpen);
