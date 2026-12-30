// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Pipelines;

/// <summary>What the wizard's choices are, for the pipelines it keeps (<see cref="PipelineSetupReconcile.Targets"/>): the options
/// as they count (chosen AND proposed by the type), as <see cref="PipelineSetupYamlInput"/> receives them. <c>DeployServer</c> is the
/// production server chosen on the summary (R-24), null when the production setup is not shown.</summary>
internal sealed record PipelineSetupReconcileChoices(
    string Prefix,
    string AnalyticsPackageTemplate,
    bool Rollback,
    bool Quality,
    bool Security,
    bool Qa,
    bool QaExtended,
    bool SecurityHistory,
    bool RunDeployAfterCandidate,
    string? DeployServer = null);

/// <summary>
/// The setup wizard run again on a project that already holds a pipeline it generated. Nothing it holds is replaced (a pipeline has
/// runs and a definition of its own), but the coordinators, the candidate and the nightly, are the pipelines that read the
/// other ones' enabled flags and names and start the deployment: left as they were written, they would ignore the QA, the
/// deployment or the fast release created by this pass (observed on 2026-11-21: a candidate without QA, whose
/// <c>on_success</c> never started the deployment). Their definition is merged by the server (only additions, every other key
/// kept, saved as the pipeline editor saves), and the summary tells which pipelines are updated and how.
/// </summary>
internal static class PipelineSetupReconcile
{
    /// <summary>The roles whose pipeline reads the other ones: the kept pipelines whose choices the wizard brings in line.</summary>
    private static readonly string[] Coordinators = [PipelineSetupRoles.Candidate, "nightly"];

    /// <summary>What each kept coordinator is asked: switch on the <c>*_ENABLED</c> variables the options now tick (for a
    /// pipeline that exists or is created in this pass), name the pipelines that now exist, and (the candidate only) start the
    /// deployment pipeline on success when the option is ticked. An option left unticked asks nothing, so nothing is switched off.</summary>
    /// <param name="selectedRoles">The pipelines the options select.</param>
    /// <param name="existing">The names of the pipelines the project already holds.</param>
    /// <param name="created">The suffixes of the pipelines this pass creates.</param>
    public static IReadOnlyList<PipelineSetupReconcileTarget> Targets(
        PipelineSetupReconcileChoices choices, IReadOnlyList<PipelineRole> selectedRoles,
        IReadOnlySet<string> existing, IReadOnlyCollection<string> created)
    {
        ArgumentNullException.ThrowIfNull(choices);
        var targets = new List<PipelineSetupReconcileTarget>();
        foreach (var role in selectedRoles.Where(role => Coordinators.Contains(role.Suffix)))
        {
            var name = NameOf(role.Suffix);
            if (!existing.Contains(name)) continue;
            bool Present(string suffix) => created.Contains(suffix) || existing.Contains(NameOf(suffix));
            targets.Add(new PipelineSetupReconcileTarget
            {
                PipelineName = name,
                TemplateName = role.TemplateName,
                EnabledFlags = EnabledFlags(choices, Present),
                Variables =
                [
                    .. PipelineSetupYamlBuilder.PipelineVariables(choices.AnalyticsPackageTemplate)
                        .Where(pair => Present(pair.Role))
                        .Select(pair => new PipelineSetupReconcileVariable { Name = pair.Variable, Value = NameOf(pair.Role) })
                ],
                DeployAfterSuccess = role.Suffix == PipelineSetupRoles.Candidate && !UmbrellaPipelines.IsValidation(name)
                    && choices.RunDeployAfterCandidate && Present(PipelineSetupRoles.DeployProd)
                    ? $"{choices.Prefix}-{PipelineSetupRoles.DeployProd}"
                    : null
            });
        }

        // R-24: a deployment or a fast release written before 2026-11-22 names the server in its YAML (deployServer); the server
        // takes that choice out and records the server in the library <slug>.prod. A definition in the current form is unchanged.
        foreach (var role in selectedRoles.Where(role => HoldsServerChoice(role.TemplateName)))
        {
            var name = $"{choices.Prefix}-{role.Suffix}";
            if (!existing.Contains(name)) continue;
            targets.Add(new PipelineSetupReconcileTarget
            {
                PipelineName = name,
                TemplateName = role.TemplateName,
                MoveDeployServerToLibrary = true,
                DeployServer = string.IsNullOrWhiteSpace(choices.DeployServer) ? null : choices.DeployServer
            });
        }

        return targets;

        string NameOf(string suffix) => PipelineSetupRoles.NameIn(existing, choices.Prefix, suffix);
    }

    private static bool HoldsServerChoice(string templateName) =>
        PipelineSetupRoles.IsDeployProdTemplate(templateName) || templateName == PipelineSetupRoles.ReleaseFastTemplate;

    /// <summary>The flags the options switch on, the ones the YAML builder writes for a created pipeline. A flag of a role whose
    /// pipeline exists nowhere is left alone: it would enable a stage that has nothing to run.</summary>
    private static List<string> EnabledFlags(PipelineSetupReconcileChoices choices, Func<string, bool> present)
    {
        var flags = new List<string>();
        if (choices.Rollback) flags.Add("APPLICATION_ROLLBACK_ENABLED");
        if (choices.Quality && present(PipelineSetupRoles.Quality)) flags.Add("APPLICATION_QUALITY_ENABLED");
        if (choices.Security && present(PipelineSetupRoles.Security)) flags.Add("APPLICATION_SECURITY_ENABLED");
        if (choices.Qa && present(PipelineSetupRoles.Qa)) flags.Add("APPLICATION_QA_ENABLED");
        if (choices.QaExtended && present(PipelineSetupRoles.QaExtended)) flags.Add("APPLICATION_QA_EXTENDED_ENABLED");
        if (choices.SecurityHistory && present(PipelineSetupRoles.SecurityHistory)) flags.Add("APPLICATION_SECURITY_HISTORY_ENABLED");
        return flags;
    }
}

/// <summary>The merge the summary shows and the creation applies: asked of the server when the summary opens (a dry run) and
/// again, for real, once the new pipelines exist. A failed read claims nothing.</summary>
internal sealed class PipelineSetupReconcileState(ApiClient api)
{
    /// <summary>What the last reading said, by pipeline; empty while nothing was read or nothing is kept.</summary>
    public IReadOnlyList<PipelineSetupReconcileItemDto> Items { get; private set; } = [];

    /// <summary>R-24: the last reading would update a kept pipeline, so the wizard has something to do even when it creates none.</summary>
    public bool HasUpdates => Items.Any(item => item.Outcome == PipelineSetupReconcileOutcome.Updated);

    /// <summary>Asks what each target would become; writes nothing.</summary>
    public async Task PreviewAsync(int projectId, IReadOnlyList<PipelineSetupReconcileTarget> targets)
    {
        Items = targets.Count == 0 ? [] : await RunAsync(projectId, targets, dryRun: true) ?? [];
    }

    /// <summary>Applies the merge; null when the server could not be reached or refused the request (the pipelines are then as
    /// they were). A refusal of one pipeline is an item answered as skipped, not a failure.</summary>
    public async Task<IReadOnlyList<PipelineSetupReconcileItemDto>?> ApplyAsync(
        int projectId, IReadOnlyList<PipelineSetupReconcileTarget> targets)
    {
        if (targets.Count == 0) return [];
        var items = await RunAsync(projectId, targets, dryRun: false);
        if (items is not null) Items = items;
        return items;
    }

    /// <summary><see cref="ApplyAsync"/>, then tells by pipeline what was updated (a success), and what is kept as it is and why (a
    /// warning); a server that could not be reached says the pipelines are as they were. Never throws: it ends the wizard.</summary>
    public async Task ApplyAndTellAsync(
        int projectId, IReadOnlyList<PipelineSetupReconcileTarget> targets, NotifyHelper toast, IStringLocalizer<AppStrings> localizer)
    {
        if (await ApplyAsync(projectId, targets) is not { } items)
        {
            toast.Notify(LyraSeverity.Warning, "PipelineSetupReconcileTitle", localizer["PipelineSetupReconcileFailed"].Value);
            return;
        }

        foreach (var item in items.Where(item => item.Outcome != PipelineSetupReconcileOutcome.Unchanged))
            toast.Notify(item.Outcome == PipelineSetupReconcileOutcome.Updated ? LyraSeverity.Success : LyraSeverity.Warning,
                "PipelineSetupReconcileTitle", PipelineSetupReconcileText.Sentence(localizer, item));
    }

    private async Task<IReadOnlyList<PipelineSetupReconcileItemDto>?> RunAsync(
        int projectId, IReadOnlyList<PipelineSetupReconcileTarget> targets, bool dryRun)
    {
        try
        {
            var result = await api.Pipelines.ReconcileSetupAsync(
                new PipelineSetupReconcileRequest { ProjectId = projectId, DryRun = dryRun, Targets = [.. targets] });
            return result?.Items;
        }
        catch (Exception exception) when (RunParametersReading.IsTransportFailure(exception))
        {
            // Nothing is read, so nothing is claimed.
            return null;
        }
    }
}
