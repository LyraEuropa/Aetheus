// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Pipelines;

/// <summary>The catalog functions an agent may be too old to have, as a stage reads them in <c>AGENT_OPTIONAL_FUNCTIONS</c>
/// (ADR-067).</summary>
public static class PipelineOptionalFunctions
{
    /// <summary>The names, separated by commas, of the functions with an <see cref="PipelineFunctionDescriptor.OptionalCapability"/>
    /// the agent declares (the JSON list of its heartbeat); empty for an agent older than all of them.</summary>
    public static string DeclaredBy(string? agentCapabilitiesJson) =>
        string.Join(',', PipelineFunctionCatalog.All
            .Where(function => function.OptionalCapability is { } capability
                && AgentCapabilities.IsDeclared(agentCapabilitiesJson, capability))
            .Select(function => function.Name));
}
