// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Pipelines;

/// <summary>A picked release fills the sole required string parameter without a default that is named as a version
/// (<c>candidateVersion</c>, <c>applicationVersion</c>, <c>version</c>). Sharing this rule between dialogs and fields
/// avoids guessing when multiple targets exist. Any other required text is never a version: the production server a
/// deployment also asks for (<see cref="RunParameterServerOffer.ParameterName"/>, recette R-76), a reason, or a link
/// such as the stale <c>ciRunUrl</c> a release version was written into in production on 2026-11-22.</summary>
internal static class RunParameterTargets
{
    private const string VersionSuffix = "version";

    internal static string? ReleaseFillTarget(IEnumerable<PipelineRunParameterDto> parameters) =>
        parameters
            .Where(p => p.Required
                && string.IsNullOrWhiteSpace(p.Default)
                && p.Name != RunParameterServerOffer.ParameterName
                && p.Name.EndsWith(VersionSuffix, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrEmpty(p.Type) || p.Type.Equals("string", StringComparison.OrdinalIgnoreCase)))
            .Select(p => p.Name)
            .ToList() is [var single] ? single : null;
}
