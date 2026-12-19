// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.VariableLibraries;
using Aetheus.Back.Exceptions;
using Aetheus.Back.Services;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>What merging the wizard's choices into one pipeline amounts to, written nowhere: the answer for that pipeline, and,
/// when it is to be updated, the pipeline and the definition to write, and (R-24) the server to record in the project's library
/// <c>&lt;slug&gt;.prod</c> before it.</summary>
public sealed record PipelineSetupReconcilePlan(
    PipelineSetupReconcileItemDto Item, PipelineDto? Pipeline, string? Yaml, PipelineSetupReconcileServerRecord? ServerRecord = null);

/// <summary>R-24: <see cref="PipelineProductionServerDefault.LibraryEntryKey"/> to write in the library <paramref name="LibraryId"/>
/// (<paramref name="LibraryName"/>) with <paramref name="Server"/>. <paramref name="Replace"/> is the user's choice in the
/// wizard: only then is a non-empty value the library holds replaced.</summary>
public sealed record PipelineSetupReconcileServerRecord(int LibraryId, string LibraryName, string Server, bool Replace);

/// <summary>
/// The setup wizard run again on a project that already holds a pipeline it generated: the candidate (and the nightly) are
/// brought in line with the new choices (the enabled flags, the names of the pipelines that now exist, the deployment chain)
/// instead of being kept as they were written. R-24: a deployment or a fast release written before 2026-11-22 loses the
/// <c>deployServer</c> choice its YAML declared, and the server it named is recorded in the project's library
/// <c>&lt;slug&gt;.prod</c>, where a launch reads it (<see cref="PipelineProductionServerDefault"/>).
/// </summary>
public interface IPipelineSetupReconcileService
{
    /// <summary>What each target would become, written nowhere, so that the caller can authorize each update on its pipeline.
    /// A pipeline the project lacks, one that extends another template, or one the merge cannot keep as written is
    /// answered as skipped, with the reason.</summary>
    Task<IReadOnlyList<PipelineSetupReconcilePlan>> PlanAsync(PipelineSetupReconcileRequest request, CancellationToken ct);

    /// <summary>Writes the plan of a pipeline as the update of the pipeline editor does: validated as the save validates it,
    /// then <see cref="IPipelineService.UpdatePipelineAsync"/> (the file committed to the configuration repository, a
    /// repository change Aetheus has not seen refuses the write, audited and broadcast). The server of the plan is recorded in
    /// the library first, through <see cref="IVariableLibraryService"/> as the production setup records it, so the YAML never
    /// loses its server before the library holds it. A refusal is answered as skipped, in the server's own words.</summary>
    Task<PipelineSetupReconcileItemDto> ApplyAsync(PipelineSetupReconcilePlan plan, CancellationToken ct);
}

/// <inheritdoc cref="IPipelineSetupReconcileService"/>
public sealed class PipelineSetupReconcileService(
    IPipelineService pipelineService,
    IPipelineRepository pipelines,
    IVariableLibraryService libraries,
    IAuditService audit,
    ILogger<PipelineSetupReconcileService> logger) : IPipelineSetupReconcileService
{
    private const int LibrarySearchPageSize = 50;

    public async Task<IReadOnlyList<PipelineSetupReconcilePlan>> PlanAsync(PipelineSetupReconcileRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Two targets for one pipeline would each be merged from the definition as it is now, the second overwriting the first.
        if (request.Targets.GroupBy(target => target.PipelineName, StringComparer.Ordinal).Any(group => group.Count() > 1))
        {
            throw new BadRequestException("Each pipeline may appear only once in the targets.");
        }

        var held = await pipelines.GetPipelineDefinitionsForProjectAsync(request.ProjectId, ct).ConfigureAwait(false);
        var plans = new List<PipelineSetupReconcilePlan>();
        foreach (var target in request.Targets)
        {
            plans.Add(await PlanTargetAsync(target, held, ct).ConfigureAwait(false));
        }

        return plans;
    }

    public async Task<PipelineSetupReconcileItemDto> ApplyAsync(PipelineSetupReconcilePlan plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Item.Outcome != PipelineSetupReconcileOutcome.Updated || plan.Pipeline is not { } pipeline || plan.Yaml is not { } yaml)
        {
            return plan.Item;
        }

        try
        {
            // The same gate as PUT api/pipelines/{id}: what is refused there is refused here, with its reasons.
            var validation = await pipelineService.ValidateYamlStrictAsync(
                yaml, pipeline.ProjectId, pipeline.EnvironmentId, pipeline.ProjectServerId, ct: ct).ConfigureAwait(false)
                ?? pipelineService.ValidateYamlStrict(yaml);
            if (!validation.IsValid)
            {
                return Skipped(plan.Item, PipelineSetupReconcileSkipReason.Refused, string.Join("; ", validation.Errors));
            }

            if (plan.ServerRecord is { } record)
            {
                await RecordServerAsync(record, ct).ConfigureAwait(false);
            }

            var updated = await pipelineService.UpdatePipelineAsync(pipeline.Id, new UpdatePipelineRequest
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
            }, ct).ConfigureAwait(false);
            if (updated is null)
            {
                return Skipped(plan.Item, PipelineSetupReconcileSkipReason.NotFound, null);
            }
        }
        catch (Exception exception) when (exception is BadRequestException or ConflictException or NotFoundException)
        {
            logger.LogWarning(exception, "The setup wizard could not update the pipeline '{Pipeline}'.", pipeline.Name);
            return Skipped(plan.Item, PipelineSetupReconcileSkipReason.Refused, exception.Message);
        }

        // The update logs "Updated"; this line says what the update was.
        await audit.LogAsync("SetupReconciled", "Pipeline", pipeline.Id, Describe(plan.Item), ct).ConfigureAwait(false);
        return plan.Item;
    }

    private async Task<PipelineSetupReconcilePlan> PlanTargetAsync(
        PipelineSetupReconcileTarget target, List<(int Id, string Name, string Yaml)> held, CancellationToken ct)
    {
        var match = held.Find(pipeline => string.Equals(pipeline.Name, target.PipelineName, StringComparison.Ordinal));
        var pipeline = match.Id == 0 ? null : await pipelineService.GetPipelineAsync(match.Id, ct).ConfigureAwait(false);
        if (pipeline is null)
        {
            return Plan(Skipped(Item(target, PipelineSetupReconcileOutcome.Skipped), PipelineSetupReconcileSkipReason.NotFound, null));
        }

        // A pipeline the wizard did not generate from this template (another template, or none) is never touched.
        if (!string.Equals(PipelineSetupReconcileYamlEditor.ExtendedTemplate(pipeline.YamlDefinition), target.TemplateName, StringComparison.OrdinalIgnoreCase))
        {
            return new PipelineSetupReconcilePlan(
                Skipped(Item(target, PipelineSetupReconcileOutcome.Skipped), PipelineSetupReconcileSkipReason.OtherTemplate, null), pipeline, null);
        }

        // Every answer about a pipeline that exists carries it, so that the caller authorizes the pipeline before anything
        // about it (its state, a parse error) is told; only a plan to update carries a definition to write.
        var edit = PipelineSetupReconcileYamlEditor.Apply(pipeline.YamlDefinition, target);
        if (!edit.Succeeded)
        {
            return new PipelineSetupReconcilePlan(
                Skipped(Item(target, PipelineSetupReconcileOutcome.Skipped), PipelineSetupReconcileSkipReason.UnsupportedLayout, edit.Error), pipeline, null);
        }

        if (!edit.Changed)
        {
            return new PipelineSetupReconcilePlan(Item(target, PipelineSetupReconcileOutcome.Unchanged), pipeline, null);
        }

        var updated = new PipelineSetupReconcilePlan(
            Item(target, PipelineSetupReconcileOutcome.Updated) with { Changes = [.. edit.Changes] }, pipeline, edit.Yaml);
        return edit.Changes.FirstOrDefault(change => change.Kind == PipelineSetupReconcileChangeKind.RemoveServerChoice) is { } removed
            ? await PlanServerRecordAsync(updated, target, removed.Value, pipeline.ProjectId, ct).ConfigureAwait(false)
            : updated;
    }

    /// <summary>R-24: the server the YAML no longer names goes to the library <c>&lt;slug&gt;.prod</c>: the one picked in the
    /// wizard, else the one the old definition named. An entry already naming it is kept; an empty one is filled; one naming
    /// another server is replaced only by the server picked in the wizard, and kept otherwise (the change says so). With no
    /// library to record it in, the pipeline is kept as it is: its YAML would otherwise lose the only place that names it.</summary>
    private async Task<PipelineSetupReconcilePlan> PlanServerRecordAsync(
        PipelineSetupReconcilePlan plan, PipelineSetupReconcileTarget target, string? former, int? projectId, CancellationToken ct)
    {
        var picked = string.IsNullOrWhiteSpace(target.DeployServer) ? null : target.DeployServer.Trim();
        if ((picked ?? former) is not { } server || projectId is not { } project)
        {
            return plan;
        }

        var slug = await PipelineProjectResourceNames.FindSlugAsync(pipelines, project, ct).ConfigureAwait(false);
        var name = (slug ?? string.Empty) + PipelineProductionServerDefault.ProdLibrarySuffix;
        var library = slug is null ? null : await FindLibraryAsync(project, name, ct).ConfigureAwait(false);
        if (library is null)
        {
            return plan with
            {
                Item = Skipped(plan.Item, PipelineSetupReconcileSkipReason.NoProductionLibrary, name),
                Yaml = null
            };
        }

        var recorded = (await libraries.ExportEntriesAsync(library.Id, ct).ConfigureAwait(false))
            .Find(entry => entry.Key == PipelineProductionServerDefault.LibraryEntryKey)?.Value.Trim();
        if (string.Equals(recorded, server, StringComparison.Ordinal))
        {
            return plan;
        }

        if (!string.IsNullOrEmpty(recorded) && !string.Equals(picked, server, StringComparison.Ordinal))
        {
            return plan with { Item = plan.Item with { Changes = [.. plan.Item.Changes, Change(PipelineSetupReconcileChangeKind.KeepRecordedServer, library.Name, recorded)] } };
        }

        return plan with
        {
            Item = plan.Item with { Changes = [.. plan.Item.Changes, Change(PipelineSetupReconcileChangeKind.RecordServer, library.Name, server)] },
            ServerRecord = new PipelineSetupReconcileServerRecord(library.Id, library.Name, server, Replace: picked is not null)
        };
    }

    /// <summary>Writes the entry as the plan decided, read again first: the deployment and the fast release may both record the
    /// same server in one pass, and the second then finds it written. A value written meanwhile is replaced only by the user's
    /// choice. Never deletes an entry.</summary>
    private async Task RecordServerAsync(PipelineSetupReconcileServerRecord record, CancellationToken ct)
    {
        const string key = PipelineProductionServerDefault.LibraryEntryKey;
        var held = (await libraries.ExportEntriesAsync(record.LibraryId, ct).ConfigureAwait(false)).Find(entry => entry.Key == key);
        if (held is null)
        {
            await libraries.ImportEntriesAsync(record.LibraryId, [new CreateVariableEntryRequest { Key = key, Value = record.Server }], ct)
                .ConfigureAwait(false);
            return;
        }

        var current = held.Value.Trim();
        if (string.Equals(current, record.Server, StringComparison.Ordinal) || (current.Length > 0 && !record.Replace))
        {
            return;
        }

        await libraries.UpdateEntryAsync(record.LibraryId, held.Id, new UpdateVariableEntryRequest { Key = key, Value = record.Server }, ct)
            .ConfigureAwait(false);
    }

    private async Task<VariableLibraryDto?> FindLibraryAsync(int projectId, string name, CancellationToken ct) =>
        (await libraries.GetLibrariesAsync(
            projectId, request: new PaginationRequest { Page = 1, PageSize = LibrarySearchPageSize, Search = name }, ct: ct)
            .ConfigureAwait(false)).Items
        .FirstOrDefault(item => item.ProjectId == projectId && string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));

    private static PipelineSetupReconcilePlan Plan(PipelineSetupReconcileItemDto item) => new(item, null, null);

    private static PipelineSetupReconcileItemDto Item(PipelineSetupReconcileTarget target, PipelineSetupReconcileOutcome outcome) =>
        new() { PipelineName = target.PipelineName, Outcome = outcome };

    private static PipelineSetupReconcileItemDto Skipped(
        PipelineSetupReconcileItemDto item, PipelineSetupReconcileSkipReason reason, string? detail) =>
        item with { Outcome = PipelineSetupReconcileOutcome.Skipped, SkipReason = reason, Detail = detail, Changes = [] };

    private static PipelineSetupReconcileChangeDto Change(PipelineSetupReconcileChangeKind kind, string name, string? value) =>
        new() { Kind = kind, Name = name, Value = value };

    private static string Describe(PipelineSetupReconcileItemDto item) =>
        "Setup wizard: " + string.Join(", ", item.Changes.Select(change => change.Kind switch
        {
            PipelineSetupReconcileChangeKind.AddOnSuccess => $"on_success + '{change.Name}'",
            PipelineSetupReconcileChangeKind.RemoveServerChoice => $"parameter '{change.Name}' removed from the YAML",
            PipelineSetupReconcileChangeKind.RecordServer => $"{PipelineProductionServerDefault.LibraryEntryKey} = {change.Value} in '{change.Name}'",
            PipelineSetupReconcileChangeKind.KeepRecordedServer => $"{PipelineProductionServerDefault.LibraryEntryKey} kept in '{change.Name}'",
            _ => $"{change.Name} = {change.Value}"
        }));
}
