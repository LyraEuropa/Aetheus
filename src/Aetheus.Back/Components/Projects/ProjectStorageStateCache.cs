// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Projects;

/// <summary>The storage figures this backend computed last, served while a rewrite holds a purged table (they are
/// not read then). Empty after a restart, until a first computation.</summary>
public sealed class ProjectStorageStateCache
{
    private volatile ProjectStorageState? _last;

    public ProjectStorageState? Last => _last;

    public void Keep(ProjectStorageState state) => _last = state;
}

/// <summary>The usage of every project, as computed at <paramref name="ComputedAt"/>.</summary>
public sealed record ProjectStorageState(
    DateTime ComputedAt,
    DateTime? MeasuredAt,
    IReadOnlyList<ProjectStorageBudget> Budgets,
    IReadOnlyDictionary<string, double> BytesPerRow,
    IReadOnlyList<ProjectStorageUsageDto> Usages);
