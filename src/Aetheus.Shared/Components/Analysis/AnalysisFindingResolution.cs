// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Analysis;

/// <summary>Why an analysis closed a finding (its status became Fixed without a person deciding it). Null while the
/// finding is not closed by an analysis.</summary>
public enum AnalysisFindingResolution
{
    /// <summary>A later report of its scanner, for the same report path and branch, no longer carried it.</summary>
    NoLongerReported = 1,

    /// <summary>Its scanner ran and found no source it analyses (a not-applicable report): the language left the
    /// repository.</summary>
    ScannerFoundNothingToAnalyse = 2,

    /// <summary>The metric rule behind it is no longer crossed.</summary>
    MetricRuleNoLongerCrossed = 3,

    /// <summary>A later complete, successful run of the pipeline that produced it no longer ran its scanner (the
    /// scanner step was skipped by its condition or removed), and no other source still reports it.</summary>
    ScannerNoLongerRun = 4,

    /// <summary>The system rule behind it was removed: nothing was measured as fixed, the rule no longer exists.</summary>
    RuleRetired = 5,

    /// <summary>The threshold is still crossed, but each element past it is a finding of its own (a method over the maximum
    /// complexity): one problem is one finding.</summary>
    ReportedOnEachElement = 6
}
