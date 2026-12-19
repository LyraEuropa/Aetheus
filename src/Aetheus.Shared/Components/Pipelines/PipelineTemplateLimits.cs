// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Pipelines;

/// <summary>Size bound of the YAML content of a pipeline template version: the stored column, the API and the
/// UI forms all use it. It has to stay above the largest template the platform ships (the generic
/// <c>application-qa</c> template exceeds 50 000 characters), otherwise seeding the catalog fails at startup.</summary>
public static class PipelineTemplateLimits
{
    public const int YamlMaxLength = 200_000;
}
