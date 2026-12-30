// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>What is needed to find the definition a pipeline would run.</summary>
/// <param name="ReadsRepository">The project's repository is asked first: neither an imported pipeline nor one owned by an
/// environment or a server reads its definition there.</param>
/// <param name="BuildsRepository">Its runs take their workspace from the project's repository, whoever owns the pipeline: all but an
/// imported one, which runs the commit of the external repository it was imported at.</param>
/// <param name="Branch">The branch that definition is read on.</param>
public sealed record PipelineUsageRow(
    int Id, string Name, string YamlDefinition, bool ReadsRepository, bool BuildsRepository, int? SourceRepositoryId, string? Branch);
