// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Analysis.Quality;

internal sealed class QualitySettingsService(
    IQualitySettingsRepository repository, IQualityDecidingRuleSource decidingRules, IAuditService audit, ILogger<QualitySettingsService> logger) : IQualitySettingsService
{
    public async Task<QualitySettingsDto> GetAsync(QualitySettingsTarget target, CancellationToken ct = default)
    {
        var owner = await RequireOwnerAsync(target, ct).ConfigureAwait(false);
        var rows = await repository.GetLevelsAsync(owner.OrganizationId, target.ProjectId, ct).ConfigureAwait(false);
        var levels = Levels(rows, owner);
        var own = rows.Find(row => row.Scope() == target.Scope);
        var document = levels.Find(level => level.Scope == target.Scope)?.Document ?? QualitySettingsDocument.Empty;
        return new()
        {
            Scope = target.Scope,
            Version = own?.Version ?? 0,
            UpdatedAt = own?.UpdatedAt,
            UpdatedBy = own?.UpdatedBy,
            Settings = new(document.Values),
            Unread = [.. document.Unread.Keys],
            Inherited = [.. levels.Where(level => level.Scope != target.Scope).Select(level => new QualitySettingsLevelDto
            {
                Scope = level.Scope,
                Name = level.Name,
                Version = level.Version,
                Settings = new(level.Document.Values),
                Unread = [.. level.Document.Unread.Keys]
            })],
            Effective = [.. await decidingRules.WithStoredRulesAsync(
                owner.OrganizationId, target.ProjectId, QualitySettingsMerge.Merge(levels), ct).ConfigureAwait(false)]
        };
    }

    public async Task<QualitySettingsDto> SaveAsync(
        QualitySettingsTarget target, SaveQualitySettingsRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await RequireOwnerAsync(target, ct).ConfigureAwait(false);
        var errors = QualitySettingsValidator.TryRead(request.Settings, out var document);
        if (errors.Count > 0)
            throw new BadRequestException(
                string.Join(" ", errors.Select(error => error.Message)), [.. errors.Select(error => error.ToProblem())]);

        var settings = await repository.FindAsync(target, ct).ConfigureAwait(false)
            ?? new QualitySettings { OrganizationId = target.OrganizationId, ProjectId = target.ProjectId };
        if (settings.Version != request.Version) throw Changed();
        var stored = QualitySettingsDocument.FromJson(settings.DocumentJson);
        var changed = document!.ChangedKeys(stored);
        if (changed.Count == 0) return await GetAsync(target, ct).ConfigureAwait(false);

        document = document.KeepingUnreadOf(stored);
        settings.DocumentJson = document.ToJson();
        settings.Version++;
        settings.UpdatedBy = actor;
        if (!await repository.TrySaveAsync(settings, ct).ConfigureAwait(false)) throw Changed();
        await audit.LogAsync("QualitySettingsSaved", nameof(QualitySettings), settings.Id,
            $"scope={target};version={settings.Version};changed={string.Join(',', changed)}"
            + (document.Unread.Count == 0 ? string.Empty : $";keptUnread={string.Join(',', document.Unread.Keys)}"), ct).ConfigureAwait(false);
        return await GetAsync(target, ct).ConfigureAwait(false);
    }

    public async Task<PaginatedResult<QualitySettingsRevisionDto>> GetRevisionsAsync(
        QualitySettingsTarget target, int page, int pageSize, CancellationToken ct = default)
    {
        await RequireOwnerAsync(target, ct).ConfigureAwait(false);
        var revisions = await repository.GetRevisionsAsync(target, page, pageSize, ct).ConfigureAwait(false);
        return new()
        {
            TotalCount = revisions.TotalCount,
            Page = revisions.Page,
            PageSize = revisions.PageSize,
            Items = [.. revisions.Items.Select(revision => new QualitySettingsRevisionDto
            {
                Version = revision.Version,
                Settings = new(QualitySettingsDocument.FromJson(revision.DocumentJson).Values),
                CreatedAt = revision.CreatedAt,
                CreatedBy = revision.CreatedBy
            })]
        };
    }

    public async Task<IReadOnlyList<QualitySettingsLevel>> GetProjectLevelsAsync(int projectId, CancellationToken ct = default)
    {
        var owner = await RequireOwnerAsync(QualitySettingsTarget.Project(projectId), ct).ConfigureAwait(false);
        var levels = Levels(await repository.GetLevelsAsync(owner.OrganizationId, projectId, ct).ConfigureAwait(false), owner);
        // Said once per analysis, never at each page: the page of the settings shows the keys themselves.
        foreach (var level in levels.Where(level => level.Document.Unread.Count > 0))
            logger.LogWarning("Quality settings of {Scope} {Name}, version {Version}: ignored and kept, this version of Aetheus cannot use {Keys}.",
                level.Scope, level.Name ?? "platform", level.Version, string.Join(", ", level.Document.Unread.Keys));
        return levels;
    }

    private async Task<QualitySettingsOwner> RequireOwnerAsync(QualitySettingsTarget target, CancellationToken ct) =>
        await repository.GetOwnerAsync(target, ct).ConfigureAwait(false)
        ?? throw new NotFoundException(target.ProjectId.HasValue ? "Project not found." : "Organization not found.");

    private static List<QualitySettingsLevel> Levels(IEnumerable<QualitySettings> rows, QualitySettingsOwner owner) =>
        [.. rows.Select(row => row.ToLevel(owner)).OrderBy(level => level.Scope)];

    private static ConflictException Changed() =>
        new("These quality settings were changed since you read them. Reload and try again.", "QualitySettingsChanged");
}
