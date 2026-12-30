// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;
using Npgsql;

namespace Aetheus.Back.Components.Analysis.Quality;

internal sealed class QualitySettingsRepository(AppDbContext db) : IQualitySettingsRepository
{
    public async Task<QualitySettingsOwner?> GetOwnerAsync(QualitySettingsTarget target, CancellationToken ct)
    {
        if (target.ProjectId is { } projectId)
            return await db.Projects.AsNoTracking().Where(project => project.Id == projectId)
                .Select(project => new QualitySettingsOwner(project.OrganizationId, project.Organization!.Name, project.Name))
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (target.OrganizationId is { } organizationId)
            return await db.Organizations.AsNoTracking().Where(organization => organization.Id == organizationId)
                .Select(organization => new QualitySettingsOwner(organization.Id, organization.Name, null))
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return new(null, null, null);
    }

    public Task<List<QualitySettings>> GetLevelsAsync(int? organizationId, int? projectId, CancellationToken ct) =>
        db.QualitySettings.AsNoTracking()
            .Where(settings => settings.OrganizationId == null && settings.ProjectId == null
                || organizationId != null && settings.OrganizationId == organizationId
                || projectId != null && settings.ProjectId == projectId)
            .OrderBy(settings => settings.Id)
            .ToListAsync(ct);

    public Task<string?> GetFirstGradeOfRunAsync(int runId, CancellationToken ct) =>
        db.AnalysisEvaluations.AsNoTracking()
            .Where(evaluation => evaluation.PipelineRunId == runId && evaluation.GradeSnapshotJson.Contains("\"settingsHash\""))
            .OrderBy(evaluation => evaluation.Id)
            .Select(evaluation => evaluation.GradeSnapshotJson)
            .FirstOrDefaultAsync(ct);

    public Task<QualitySettings?> FindAsync(QualitySettingsTarget target, CancellationToken ct) =>
        db.QualitySettings.FirstOrDefaultAsync(
            settings => settings.OrganizationId == target.OrganizationId && settings.ProjectId == target.ProjectId, ct);

    public async Task<bool> TrySaveAsync(QualitySettings settings, CancellationToken ct)
    {
        if (settings.Id == 0) db.QualitySettings.Add(settings);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            // The level first, alone: its version is the concurrency token, so a race ends here and not on the unique index of
            // the revisions, which Entity Framework would log as a failure.
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        // The race itself: the version read is no longer the stored one, or the level's first row was inserted meanwhile.
        catch (DbUpdateException exception) when (exception is DbUpdateConcurrencyException
            || exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.ChangeTracker.Clear();
            return false;
        }
        settings.Revisions.Add(new QualitySettingsRevision
        {
            Version = settings.Version,
            DocumentJson = settings.DocumentJson,
            CreatedBy = settings.UpdatedBy
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitUncancellableAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async Task<PaginatedResult<QualitySettingsRevision>> GetRevisionsAsync(
        QualitySettingsTarget target, int page, int pageSize, CancellationToken ct)
    {
        var revisions = db.QualitySettingsRevisions.AsNoTracking()
            .Where(revision => revision.QualitySettings.OrganizationId == target.OrganizationId
                && revision.QualitySettings.ProjectId == target.ProjectId);
        return new()
        {
            TotalCount = await revisions.CountAsync(ct).ConfigureAwait(false),
            Items = await revisions.OrderByDescending(revision => revision.Version)
                .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct).ConfigureAwait(false),
            Page = page,
            PageSize = pageSize
        };
    }
}
