// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Aetheus.Shared.Components.Shared;

public sealed record PaginatedResult<T>
{
    public List<T> Items { get; init; } = [];
    public int TotalCount { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
    public int TotalPages => PageSize > 0 ? (int)Math.Ceiling((double)TotalCount / PageSize) : 0;
    public bool HasPrevious => Page > 1;
    public bool HasNext => Page < TotalPages;
}

public record PaginationRequest
{
    public const int MaxPageSize = PaginationDefaults.MaximumPageSize;
    public const int DefaultPageSize = PaginationDefaults.DefaultPageSize;

    [Range(1, int.MaxValue)]
    public int Page { get; init; } = 1;

    public int PageSize { get; init; } = DefaultPageSize;

    [StringLength(200)]
    public string? Search { get; init; }

    [StringLength(50)]
    public string? SortBy { get; init; }
    public bool SortDescending { get; init; }

    /// <summary>At most this many column filters travel with one page request.</summary>
    public const int MaxFilters = 10;

    /// <summary>At most this many sort keys travel with one page request.</summary>
    public const int MaxSorts = 3;

    /// <summary>Optional grid filters applied after organisation scope and before counting. Omitted
    /// filters preserve compatibility with clients that send none.</summary>
    [MaxLength(MaxFilters)]
    public List<GridFilter>? Filters { get; init; }

    /// <summary>The <see cref="GroupBy"/> value of a list grouped by the project of its rows.</summary>
    public const string GroupByProject = "ProjectName";

    /// <summary>
    /// The column a grouped grid groups its rows on: the server orders its rows by it first, so each
    /// page holds whole groups in a row and the reader's sort applies inside each group (O-11). Only the
    /// lists that offer a grouping read it (<see cref="GroupByProject"/>); null leaves the order alone.
    /// </summary>
    [StringLength(50)]
    public string? GroupBy { get; init; }

    /// <summary>Whether the rows are asked grouped by their project; read from <see cref="GroupBy"/>, never sent.</summary>
    [JsonIgnore]
    public bool GroupsByProject => string.Equals(GroupBy, GroupByProject, StringComparison.OrdinalIgnoreCase);

    /// <summary>Sort keys of a server-side grid. When present they replace <see cref="SortBy"/>.</summary>
    [MaxLength(MaxSorts)]
    public List<GridSort>? Sorts { get; init; }

    /// <summary>
    /// Returns clamped (Page, PageSize) values that are always safe to forward to a repository,
    /// even when the request was constructed manually outside the [ApiController] model-binding pipeline.
    /// </summary>
    public (int Page, int PageSize) Normalize()
    {
        var page = Page < 1 ? 1 : Page;
        var pageSize = PaginationDefaults.Clamp(PageSize);
        return (page, pageSize);
    }
}

public sealed record TaskPaginationRequest : PaginationRequest
{
    public TaskExecutionStatus? Status { get; init; }

    /// <summary>Optional single-server scope. When set, only that server's tasks are returned (still
    /// intersected with the caller's accessible servers). Drives the per-server tasks view so it
    /// shares the full feature set of the global /tasks page.</summary>
    public int? ServerId { get; init; }
}

public sealed record ImportResultDto
{
    public int ImportedCount { get; init; }
}
