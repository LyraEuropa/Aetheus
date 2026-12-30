// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>A pipeline whose definition takes its workspace from a repository it names (<c>source: repository:</c>), and the
/// branch it asks of it (null: the repository's default branch).</summary>
public sealed record PipelineNamedSource(string Pipeline, string Repository, string? Branch);
