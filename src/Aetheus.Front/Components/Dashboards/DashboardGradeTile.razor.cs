// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Front.Components.Dashboards;

public partial class DashboardGradeTile : IDisposable
{
    private const string CacheKey = "dashboard:grade-portfolio";
    private readonly CancellationTokenSource _lifetime = new();
    private IReadOnlyList<GradeCount> _grades = [];
    private bool _loading = true;
    private bool _loadFailed;

    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private ListCacheService Cache { get; set; } = default!;
    [Inject] private PermissionService Permissions { get; set; } = default!;
    [Inject] private QualityChangeNotifier QualityChange { get; set; } = default!;
    [Inject] private ILogger<DashboardGradeTile> Logger { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    /// <summary>One grade and the projects at it.</summary>
    internal sealed record GradeCount(AnalysisGrade Grade, int Count);

    /// <summary>The grades that at least one project has, best first, each with its project count. A project
    /// without a grade yet is not counted. The counting is one pass over the list the Quality menu already reads.</summary>
    internal static IReadOnlyList<GradeCount> Count(IEnumerable<AnalysisPortfolioProjectDto> projects) =>
        [.. projects
            .Select(project => project.Grade?.OverallGrade)
            .OfType<AnalysisGrade>()
            .GroupBy(grade => grade)
            .OrderBy(group => group.Key)
            .Select(group => new GradeCount(group.Key, group.Count()))];

    private int GradedProjectCount => _grades.Sum(grade => grade.Count);

    private IReadOnlyList<LyraChartSlice> Slices =>
        [.. _grades.Select(grade => new LyraChartSlice(grade.Grade.ToString(), grade.Count))];

    private string[] LegendItems => [.. _grades.Select(grade => $"{grade.Grade} ({grade.Count.ToString(CultureInfo.CurrentCulture)})")];

    /// <summary>Names, for the stylesheet, the grade of every slice position: the donut draws only the grades
    /// present, so position i is the i-th of them.</summary>
    private string ChartClass => "grade-donut " + string.Join(' ',
        _grades.Select((grade, index) => $"grade-donut-slot-{index.ToString(CultureInfo.InvariantCulture)}-{grade.Grade.ToString().ToLowerInvariant()}"));

    protected override async Task OnInitializedAsync()
    {
        QualityChange.OnChanged += OnQualityChanged;
        Cache.Seed<List<AnalysisPortfolioProjectDto>>(CacheKey, cached => _grades = Count(cached));
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (!Permissions.CanReadAny(ResourceType.Project))
        {
            _loading = false;
            return;
        }

        try
        {
            var ticket = Cache.Begin();
            var projects = await Api.Analysis.GetAnalysisPortfolioProjectsAsync(_lifetime.Token);
            if (Cache.TryStore(ticket, CacheKey, projects)) _grades = Count(projects);
            _loadFailed = false;
        }
        catch (HttpRequestException ex)
        {
            // Handled by ErrorNotificationHandler/AuthDelegatingHandler; the tile says it could not read.
            Logger.LogWarning(ex, "[DashboardGradeTile] Grades load failed");
            _loadFailed = true;
        }
        finally
        {
            _loading = false;
        }
    }

    private void OnQualityChanged() => _ = InvokeAsync(async () =>
    {
        await LoadAsync();
        StateHasChanged();
    });

    public void Dispose()
    {
        QualityChange.OnChanged -= OnQualityChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
