// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Agent.Core.Operations;

/// <summary>
/// The C# project cycles of a complexity step that measures C# and GDScript together. Such a step publishes one
/// <c>architecture.cycles</c> metric, not one per language: <see cref="ArchitectureAnalysisPublisher"/> leaves it out
/// and records its count here, and <see cref="SourceComplexityPublisher"/> publishes the sum of that count and the
/// GDScript module cycles (docs/contracts/godot-pipeline-recipe.md, "Une seule mesure des cycles").
/// </summary>
internal sealed class ProjectCycleShare
{
    /// <summary>Set once the C# architecture was analyzed; null while it was not.</summary>
    public int? CSharpProjectCycles { get; set; }
}
