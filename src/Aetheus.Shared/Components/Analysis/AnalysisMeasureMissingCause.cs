// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Analysis;

/// <summary>Why a measure of a grade was not taken, when the run knows it.</summary>
public enum AnalysisMeasureMissingCause
{
    /// <summary>The agent that ran the build is older than the function that takes the measure (ADR-067).</summary>
    AgentTooOld
}
