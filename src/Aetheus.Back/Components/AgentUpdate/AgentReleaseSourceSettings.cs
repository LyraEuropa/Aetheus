// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.AgentUpdate;

/// <summary>The configuration of the agent release source, with its defaults.</summary>
internal static class AgentReleaseSourceSettings
{
    internal const string DefaultSourcePipeline = "aetheus-agent";
    internal const string DefaultArtifactName = "AgentRelease-artifacts";
    internal static readonly TimeSpan DefaultRefreshInterval = TimeSpan.FromMinutes(2);

    /// <summary>The agent's fast release pipeline, the second publisher of agent releases (ADR-062): the agent
    /// release of <see cref="DefaultSourcePipeline"/> without its test and qualification stages, for an agent fix.
    /// The two share one agent counter. A release it publishes is held to every rule a release of
    /// <see cref="DefaultSourcePipeline"/> is held to. The backend's own fast release, <c>aetheus-release-fast</c>,
    /// publishes no agent release and is not a source.</summary>
    internal const string DefaultFastReleasePipeline = "aetheus-agent-release-fast";

    internal static string SourcePipeline(IConfiguration configuration) =>
        NonEmpty(configuration["AgentReleases:SourcePipeline"]) ?? DefaultSourcePipeline;

    /// <summary>The pipelines whose runs may publish an agent release: the agent pipeline and the agent fast
    /// release pipeline (<c>AgentReleases:FastReleasePipeline</c>). Never empty, never a pattern.</summary>
    internal static IReadOnlyList<string> SourcePipelines(IConfiguration configuration) =>
    [
        .. new[]
        {
            SourcePipeline(configuration),
            NonEmpty(configuration["AgentReleases:FastReleasePipeline"]) ?? DefaultFastReleasePipeline
        }.Distinct(StringComparer.Ordinal)
    ];

    internal static string ArtifactName(IConfiguration configuration) =>
        NonEmpty(configuration["AgentReleases:ArtifactName"]) ?? DefaultArtifactName;

    /// <summary>The only branches an adoptable release may be built from, <c>develop</c> and <c>main</c>
    /// (the two protected branches of the repository rules). Deliberately not configurable: a release
    /// reaches every server, and a setting that widens the list would be a way around this check.</summary>
    internal static readonly IReadOnlyList<string> ProtectedBranches = ["develop", "main"];

    internal static TimeSpan RefreshInterval(IConfiguration configuration) =>
        configuration.GetValue<int?>("AgentReleases:RefreshSeconds") is int seconds and > 0
            ? TimeSpan.FromSeconds(seconds)
            : DefaultRefreshInterval;

    /// <summary>Where adopted archives are unpacked: <c>AgentReleases:CachePath</c>, else the temp
    /// directory. Each backend instance works in its own subdirectory, removed when it stops.</summary>
    internal static string CacheRoot(IConfiguration configuration) =>
        NonEmpty(configuration["AgentReleases:CachePath"])
        ?? Path.Combine(Path.GetTempPath(), "aetheus-agent-releases");

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
