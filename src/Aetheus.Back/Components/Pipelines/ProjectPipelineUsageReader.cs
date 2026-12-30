// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Services;
using YamlDotNet.Core;

namespace Aetheus.Back.Components.Pipelines;

public sealed class ProjectPipelineUsageReader(
    IProjectPipelineUsageRepository repo,
    IPipelineGitService pipelineGit,
    ILogger<ProjectPipelineUsageReader> logger) : IProjectPipelineUsageReader
{
    public async Task<List<PipelineNamedSource>> GetNamedSourcesAsync(int projectId, CancellationToken ct = default)
    {
        var named = new List<PipelineNamedSource>();
        foreach (var pipeline in await repo.GetPipelinesAsync(projectId, ct).ConfigureAwait(false))
        {
            var repositoryYaml = pipeline.ReadsRepository
                ? await pipelineGit.ReadProjectPipelineYamlAsync(
                    projectId, pipeline.Name, ct, pipeline.Branch, pipeline.SourceRepositoryId).ConfigureAwait(false)
                : null;
            var source = ReadSource(pipeline, string.IsNullOrWhiteSpace(repositoryYaml) ? pipeline.YamlDefinition : repositoryYaml);
            if (!string.IsNullOrWhiteSpace(source?.Repository))
                named.Add(new PipelineNamedSource(
                    pipeline.Name, source.Repository.Trim(), string.IsNullOrWhiteSpace(source.Branch) ? null : source.Branch.Trim()));
        }
        return named;
    }

    public Task<bool> HasUnfinishedRunAsync(int projectId, CancellationToken ct = default) => repo.HasUnfinishedRunAsync(projectId, ct);

    private PipelineSourceDefinition? ReadSource(PipelineUsageRow pipeline, string yaml)
    {
        try
        {
            return YamlParsingHelper.Deserializer.Deserialize<PipelineYamlDefinition?>(yaml)?.Source;
        }
        catch (YamlException exception)
        {
            logger.LogInformation(exception, "Pipeline {PipelineId} has a definition that cannot be read: its source is unknown and it cannot run", pipeline.Id);
            return null;
        }
    }
}
