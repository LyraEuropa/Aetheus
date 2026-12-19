// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Pipelines;

/// <summary>The rows picked with the checkbox column of the pipeline list. The list reads its rows again on every live
/// event, so the pick is kept by pipeline id; what an action takes is only the picked rows the list still shows (a
/// filter, a chip or a deletion that took a row out of sight also takes it out of the pick).</summary>
internal sealed class PipelineListSelection
{
    private IReadOnlyList<PipelineDependencyDto> _picked = [];

    /// <summary>The rows picked in the grid, as the grid reports them.</summary>
    public IReadOnlyList<PipelineDependencyDto> Picked => _picked;

    public void Set(IReadOnlyList<PipelineDependencyDto> picked) => _picked = picked;

    public void Clear() => _picked = [];

    /// <summary>Picks the first rows of the list, in its order, up to <paramref name="max"/> (one action takes that
    /// many at most); returns how many rows the list holds.</summary>
    public int PickAll(IReadOnlyList<PipelineDependencyDto> visible, int max)
    {
        _picked = [.. visible.Take(max)];
        return visible.Count;
    }

    /// <summary>Keeps the pick on the rows read again: a row that is gone is no longer picked, a row that stays is
    /// the freshly read one.</summary>
    public void Refresh(IEnumerable<PipelineDependencyDto> current)
    {
        if (_picked.Count == 0) return;
        var ids = _picked.Select(row => row.Id).ToHashSet();
        _picked = [.. current.Where(row => ids.Contains(row.Id))];
    }

    /// <summary>The picked rows that are in <paramref name="visible"/>, as the fleet rows the actions work on. A
    /// pipeline the fleet does not describe (the fleet could not be read) is one that extends no template: it can
    /// be deleted, not updated.</summary>
    public IReadOnlyList<PipelineFleetItemDto> ActionRows(
        IReadOnlyList<PipelineDependencyDto> visible, IReadOnlyDictionary<int, PipelineFleetItemDto> fleet)
    {
        if (_picked.Count == 0) return [];
        var shown = visible.Select(row => row.Id).ToHashSet();
        return [.. _picked
            .Where(row => shown.Contains(row.Id))
            .Select(row => fleet.GetValueOrDefault(row.Id) ?? new PipelineFleetItemDto
            {
                PipelineId = row.Id,
                PipelineName = row.Name,
                ProjectId = row.ProjectId,
                Freshness = PipelineFleetFreshness.OffCatalog
            })];
    }
}
