// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Recette R-63 (production incident of 2026-11-24): the environment sample a deployment renders comes from the
/// project's configuration repository first (ADR-057), a file the setup wizard wrote once and never overwrites. When the
/// project's own sample at the deployed commit has since gained entries, the configuration repository's file still wins
/// and those entries silently never reach the deployment: a vault secret only reaches a step through that file, so the
/// application started without it and crashed. This finds the entries the source's sample declares and the
/// configuration repository's lacks: the <c>#{NAME}#</c> placeholders, and the variable names (the key before <c>=</c>)
/// since the production incident of 2026-12-01, where the source renamed <c>ENV=#{DEPLOY_ENV}#</c> to
/// <c>APP_ENV=#{DEPLOY_ENV}#</c> with the same placeholder and the Compose file then missed <c>APP_ENV</c>. The
/// precedence itself is unchanged: entries only the configuration repository declares are fine, and a source without
/// the file, or no configuration repository at all, raises nothing.
/// </summary>
internal static class PipelineEnvTemplateStaleness
{
    /// <summary>The configuration repository's sample is older than the source's: <see cref="MissingPlaceholders"/> are
    /// the <c>#{NAME}#</c> entries and <see cref="MissingKeys"/> the variable names only the source declares, each in the
    /// source's order.</summary>
    internal sealed record Finding(
        string RepositoryName, IReadOnlyList<string> MissingPlaceholders, IReadOnlyList<string> MissingKeys)
    {
        /// <summary>Every missing entry once: the placeholders, then the variable names not already listed.</summary>
        public IReadOnlyList<string> Missing { get; } = MissingPlaceholders
            .Concat(MissingKeys.Where(key => !MissingPlaceholders.Contains(key, StringComparer.OrdinalIgnoreCase)))
            .ToList();
    }

    /// <summary>Null when the configuration repository does not hold <paramref name="path"/> (the source is then read
    /// directly), when there is no immutable revision to read the source at, when the source has no such file, or when
    /// the source declares nothing the configuration repository lacks.</summary>
    public static async Task<Finding?> FindAsync(
        IProjectConfigRepositoryService configRepository, IPipelineGitService pipelineGit,
        int projectId, string path, string? sourceRevision, int? sourceRepositoryId, CancellationToken ct)
    {
        if (!PipelineRunHelpers.IsGitCommitHash(sourceRevision)) return null;
        if (await configRepository.ReadFromConfigurationAsync(projectId, path, ct).ConfigureAwait(false) is not { } configured)
            return null;
        if (await pipelineGit.ReadProjectConfigAtRevisionAsync(projectId, path, sourceRevision!, ct, sourceRepositoryId)
                .ConfigureAwait(false) is not { } source)
            return null;

        var declared = new HashSet<string>(
            PipelineEnvTemplateRenderer.ReferencedNames(configured.Content), StringComparer.OrdinalIgnoreCase);
        var missing = PipelineEnvTemplateRenderer.ReferencedNames(source).Where(name => !declared.Contains(name)).ToList();
        var declaredKeys = new HashSet<string>(
            PipelineEnvTemplateRenderer.DeclaredKeys(configured.Content), StringComparer.Ordinal);
        var missingKeys = PipelineEnvTemplateRenderer.DeclaredKeys(source).Where(key => !declaredKeys.Contains(key)).ToList();
        return missing.Count == 0 && missingKeys.Count == 0
            ? null
            : new Finding(configured.RepositoryName, missing, missingKeys);
    }

    /// <summary>The entries, the file, the repository and the way out, in one English sentence.</summary>
    public static string Describe(string path, Finding finding, string sourceRevision)
    {
        ArgumentNullException.ThrowIfNull(finding);
        return $"Environment template '{path}' of the configuration repository '{finding.RepositoryName}' lacks "
            + $"{PipelineProblem.QuotedList(finding.Missing)}, which the project's own '{path}' declares at commit {sourceRevision}. The "
            + "configuration repository's file is the one deployed, so these values would never reach the application: "
            + $"add a NAME=#{{NAME}}# line for each of them to '{path}' in the repository '{finding.RepositoryName}' "
            + "(for a variable name, copy the project's own line as it is), then launch again.";
    }
}
