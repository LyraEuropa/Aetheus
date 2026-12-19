// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Pipelines;

/// <summary>What an action on the fleet's selected rows did: a title with its counts, and one line for each pipeline
/// that was not moved or deleted, with the reason.</summary>
public sealed record PipelineFleetSelectionReport(OmniSeverity Severity, string Title, IReadOnlyList<string> Lines);
