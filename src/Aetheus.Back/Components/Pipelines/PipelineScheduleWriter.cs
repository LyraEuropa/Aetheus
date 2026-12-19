// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>Writes a schedule change to a pipeline the caller was authorized to write.</summary>
public interface IPipelineScheduleWriter
{
    /// <summary>Writes <paramref name="change"/>, from <see cref="PipelineScheduleWriter.Prepare"/>, to
    /// <paramref name="pipeline"/>, as the fleet update rewrites a definition: through
    /// <see cref="IPipelineService.UpdatePipelineAsync"/>, so the file is committed, a repository change
    /// Aetheus has not seen refuses the write, a failed save puts the file back, and the change is audited
    /// and broadcast. A change that changes nothing writes nothing.</summary>
    Task<PipelineDto> ApplyAsync(PipelineDto pipeline, PipelineScheduleChangeResult change, bool enabled, CancellationToken ct);

    /// <summary>Stores <paramref name="branch"/> as the source branch of <paramref name="pipeline"/> (recette R-5, user decision
    /// 2026-11-09): the branch its definition, hence its schedule, is read on from now on. It goes through
    /// <see cref="IPipelineService.UpdatePipelineAsync"/> with every other setting kept, so the repository's file on that branch
    /// is adopted as the update does, a failed save puts things back, and the change is audited and broadcast. The same branch
    /// again writes nothing. Only <see cref="ScheduleDefaults.SourceBranchChoices"/> are accepted (<see cref="BadRequestException"/>);
    /// a stored branch other than <paramref name="expectedBranch"/> is a <see cref="ConflictException"/>.</summary>
    Task<PipelineDto> ChangeSourceBranchAsync(PipelineDto pipeline, string branch, string? expectedBranch, CancellationToken ct);

    /// <summary>Recette R-40: writes <paramref name="yaml"/>, from <see cref="PipelineScheduleWriter.PrepareAfter"/>, to
    /// <paramref name="pipeline"/> the same way as <see cref="ApplyAsync"/> (strict validation, which checks that the
    /// followed pipeline is of the same organization, commit, audit), so that it starts after <paramref name="upstream"/>.</summary>
    Task<PipelineDto> ApplyAfterAsync(PipelineDto pipeline, string yaml, PipelineAfterIdentity upstream, CancellationToken ct);

    /// <summary>Recette R-40: pipeline <paramref name="upstreamPipelineId"/> when it belongs to a project of the organization
    /// of pipeline <paramref name="pipelineId"/>; null otherwise, whether it does not exist or is of another organization.</summary>
    Task<PipelineAfterIdentity?> FindUpstreamAsync(int pipelineId, int upstreamPipelineId, CancellationToken ct);
}

/// <inheritdoc cref="IPipelineScheduleWriter"/>
public sealed class PipelineScheduleWriter(
    IPipelineService pipelineService,
    IAuditService audit,
    IPipelineSchedulePlanService? planService = null,
    IPipelineAfterTriggerRepository? afterTriggers = null) : IPipelineScheduleWriter
{
    public async Task<PipelineAfterIdentity?> FindUpstreamAsync(int pipelineId, int upstreamPipelineId, CancellationToken ct)
    {
        if (planService is null || afterTriggers is null) return null; // nothing to resolve with: nothing is found
        var organizationId = (await planService.FindTargetAsync(pipelineId, ct).ConfigureAwait(false))?.OrganizationId;
        return organizationId is { } organization
            ? await afterTriggers.GetInOrganizationAsync(organization, upstreamPipelineId, ct).ConfigureAwait(false)
            : null;
    }

    /// <summary>The change <paramref name="request"/> asks of <paramref name="pipeline"/>, written nowhere, so
    /// that the caller can tell what it amounts to before authorizing it. What the caller last read no
    /// longer being true is a <see cref="ConflictException"/>; a change the YAML cannot take is a
    /// <see cref="BadRequestException"/>.</summary>
    public static PipelineScheduleChangeResult Prepare(PipelineDto pipeline, UpdatePipelineScheduleRequest request)
    {
        EnsureUnchanged(pipeline, request.ExpectedCronExpression, request.ExpectedEnabled);
        var change = request.Frequency is { } frequency
            ? PipelineScheduleChange.Prepare(
                pipeline.YamlDefinition,
                new ScheduleFrequencySpec(frequency, request.Day, request.Hour, request.Minute),
                request.Enabled)
            : PipelineScheduleChange.PrepareEnabled(pipeline.YamlDefinition, request.Enabled);
        return change.Succeeded ? change : throw new BadRequestException(change.Error!);
    }

    /// <summary>Recette R-40: the YAML that makes <paramref name="pipeline"/> start after <paramref name="upstream"/>, written
    /// nowhere. What the caller last read no longer being true is a <see cref="ConflictException"/>; a change the YAML
    /// cannot take (itself, a webhook pipeline, an unknown start, a layout the editor cannot keep) is a
    /// <see cref="BadRequestException"/>.</summary>
    public static string PrepareAfter(PipelineDto pipeline, PipelineAfterIdentity upstream, UpdatePipelineAfterRequest request)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(upstream);
        ArgumentNullException.ThrowIfNull(request);
        EnsureUnchanged(pipeline, request.ExpectedCronExpression, request.ExpectedEnabled);
        if (upstream.PipelineId == pipeline.Id) throw new BadRequestException(PipelineAfterTriggerValidator.SelfReferenceError);
        if (string.Equals(PipelineScheduleReader.Read(pipeline.YamlDefinition)?.Trigger, "webhook", StringComparison.OrdinalIgnoreCase))
            throw new BadRequestException("This pipeline is started by a webhook, so it cannot be started after another one here.");

        var when = request.When.Trim().ToLowerInvariant();
        var edit = PipelineAfterYamlEditor.SetAfter(pipeline.YamlDefinition, upstream.ProjectName, upstream.PipelineName, when);
        if (!edit.Succeeded) throw new BadRequestException(edit.Error!);
        var readBack = YamlParsingHelper.ParseAndValidate(edit.Yaml!, out var error)
            ?? throw new BadRequestException($"The pipeline YAML would be refused: {error}");
        return PipelineAfterTriggers.IsAfterTrigger(readBack.Trigger) && readBack.After is { } after
            && PipelineAfterTriggers.References(after, null, upstream.ProjectName, upstream.PipelineName)
            ? edit.Yaml!
            : throw new BadRequestException("The pipeline would not read back the pipeline it starts after.");
    }

    public async Task<PipelineDto> ApplyAfterAsync(
        PipelineDto pipeline, string yaml, PipelineAfterIdentity upstream, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(upstream);
        if (string.Equals(yaml, pipeline.YamlDefinition, StringComparison.Ordinal)) return pipeline;
        var updated = await ValidateAndUpdateAsync(pipeline, yaml, ct).ConfigureAwait(false);
        await audit.LogAsync(
            "AfterTriggerChanged", "Pipeline", pipeline.Id,
            $"starts after '{upstream.ProjectName}/{upstream.PipelineName}' (pipeline {upstream.PipelineId})", ct).ConfigureAwait(false);
        return updated;
    }

    private static void EnsureUnchanged(PipelineDto pipeline, string? expectedCron, bool expectedEnabled)
    {
        var current = PipelineScheduleReader.Read(pipeline.YamlDefinition)?.Schedule ?? string.Empty;
        var enabled = pipeline.TriggerType == PipelineTriggerType.Schedule;
        if (current != (expectedCron ?? string.Empty) || enabled != expectedEnabled)
        {
            throw new ConflictException(
                $"The schedule of pipeline '{pipeline.Name}' changed since it was read. Reload it before changing it.");
        }
    }

    // The same gate as PUT api/pipelines/{id}: what is refused there is refused here.
    private async Task<PipelineDto> ValidateAndUpdateAsync(PipelineDto pipeline, string yaml, CancellationToken ct)
    {
        var validation = await pipelineService.ValidateYamlStrictAsync(
            yaml, pipeline.ProjectId, pipeline.EnvironmentId, pipeline.ProjectServerId, ct: ct).ConfigureAwait(false);
        if (!validation.IsValid)
        {
            throw new BadRequestException(string.Join("; ", validation.Errors));
        }

        return await pipelineService.UpdatePipelineAsync(pipeline.Id, new UpdatePipelineRequest
        {
            Name = pipeline.Name,
            Description = pipeline.Description,
            YamlDefinition = yaml,
            ProjectId = pipeline.ProjectId,
            SourceRepositoryId = pipeline.SourceRepositoryId,
            SourceBranch = pipeline.SourceBranch,
            EnvironmentId = pipeline.EnvironmentId,
            ProjectServerId = pipeline.ProjectServerId,
            AiRunnerProfileId = pipeline.AiRunnerProfileId
        }, ct).ConfigureAwait(false) ?? throw new NotFoundException($"Pipeline {pipeline.Id} was not found.");
    }

    public async Task<PipelineDto> ApplyAsync(
        PipelineDto pipeline, PipelineScheduleChangeResult change, bool enabled, CancellationToken ct)
    {
        if (string.Equals(change.Yaml, pipeline.YamlDefinition, StringComparison.Ordinal))
        {
            return pipeline;
        }

        var updated = await ValidateAndUpdateAsync(pipeline, change.Yaml!, ct).ConfigureAwait(false);

        // The owner stays when a schedule moves, so this line is what says who moved it.
        var current = PipelineScheduleReader.Read(pipeline.YamlDefinition)?.Schedule ?? string.Empty;
        await audit.LogAsync(
            "ScheduleChanged",
            "Pipeline",
            pipeline.Id,
            $"'{current}' -> '{change.Cron ?? current}'; enabled: {pipeline.TriggerType == PipelineTriggerType.Schedule} -> {enabled}",
            ct).ConfigureAwait(false);
        return updated;
    }

    public async Task<PipelineDto> ChangeSourceBranchAsync(
        PipelineDto pipeline, string branch, string? expectedBranch, CancellationToken ct)
    {
        if (!ScheduleDefaults.SourceBranchChoices.Contains(branch, StringComparer.Ordinal))
        {
            throw new BadRequestException(
                $"A pipeline's source branch is chosen between {string.Join(" and ", ScheduleDefaults.SourceBranchChoices)} here.");
        }

        if (pipeline.ProjectId is null)
        {
            throw new BadRequestException($"Pipeline '{pipeline.Name}' has no project repository to read a branch of.");
        }

        if (!string.Equals(pipeline.SourceBranch, expectedBranch, StringComparison.Ordinal))
        {
            throw new ConflictException(
                $"The source branch of pipeline '{pipeline.Name}' changed since it was read. Reload it before changing it.");
        }

        if (string.Equals(pipeline.SourceBranch, branch, StringComparison.Ordinal))
        {
            return pipeline;
        }

        var updated = await pipelineService.UpdatePipelineAsync(pipeline.Id, new UpdatePipelineRequest
        {
            Name = pipeline.Name,
            Description = pipeline.Description,
            YamlDefinition = pipeline.YamlDefinition,
            ProjectId = pipeline.ProjectId,
            SourceRepositoryId = pipeline.SourceRepositoryId,
            SourceBranch = branch,
            EnvironmentId = pipeline.EnvironmentId,
            ProjectServerId = pipeline.ProjectServerId,
            AiRunnerProfileId = pipeline.AiRunnerProfileId
        }, ct).ConfigureAwait(false) ?? throw new NotFoundException($"Pipeline {pipeline.Id} was not found.");

        await audit.LogAsync(
            "SourceBranchChanged", "Pipeline", pipeline.Id,
            $"'{pipeline.SourceBranch ?? "default"}' -> '{branch}'", ct).ConfigureAwait(false);
        return updated;
    }
}
