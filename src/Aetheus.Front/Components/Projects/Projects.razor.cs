// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Components.Web;

namespace Aetheus.Front.Components.Projects;

public partial class Projects : IAsyncDisposable
{
    [Inject] private ILogger<Projects> Logger { get; set; } = default!;
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private BreadcrumbService Breadcrumb { get; set; } = default!;
    [Inject] private PermissionService Permissions { get; set; } = default!;
    [Inject] private HubConnectionFactory HubFactory { get; set; } = default!;
    [Inject] private OmniDialogService Dialog { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private IUserPreferences Preferences { get; set; } = default!;
    [Inject] private ListCacheService Cache { get; set; } = default!;
    [Inject] private NotifyHelper Toast { get; set; } = default!;

    private List<ProjectDto> _projects = [];
    /// <summary>Recette R-74: the projects being deleted at the last read (id, name), and the filter of that read.</summary>
    private Dictionary<int, string> _deletingProjects = [];
    private string? _deletingReadKey;
    private int _totalCount;
    private bool _loading;
    private bool _canWrite;
    private string? _search;
    private ProjectStatus? _statusFilter;
    private ProjectSortOption _sortOption = ProjectSortOption.Activity;
    private ProjectViewMode _viewMode = ProjectViewMode.Comfortable;
    private bool _favoritesOnly;
    private HashSet<int> _favoriteProjectIds = [];

    private List<OmniOption<ProjectStatus?>> _statusOptions = [];
    private List<OmniOption<ProjectSortOption>> _sortOptions = [];
    private HubConnection? _hubConnection;
    private HubConnection? _pipelineHub;
    private bool _disposed;
    private readonly TrailingReloadCoalescer _pipelineReload = new(1000);

    // D19-8: the search is not part of the key. It filters the loaded list on the client; only the status is asked of the server.
    private string CacheKey => $"projects:{_statusFilter}";

    private void ApplyProjects(PaginatedResult<ProjectDto> result)
    {
        _projects = result.Items;
        _totalCount = result.TotalCount;
        AnnounceEndedDeletions();
    }

    /// <summary>Recette R-74: a deletion runs in the background and the list follows it through the live update. When
    /// a project that was being deleted at the last read (under the same filter) is no longer, its end is said: gone
    /// means deleted; back with a failure means nothing was deleted, and why; back waiting for its cleanup means
    /// something stayed on a server (recette R-51).</summary>
    private void AnnounceEndedDeletions()
    {
        if (CacheKey == _deletingReadKey)
        {
            foreach (var (projectId, name) in _deletingProjects)
            {
                var project = _projects.FirstOrDefault(item => item.Id == projectId);
                if (project is { DeletionStartedAt: not null }) continue;
                if (project is null)
                    Toast.Success("ProjectDeletionEndedTitle", "ProjectDeletionEnded", name);
                else if (project.DeletionFailure is { Length: > 0 } failure)
                    Toast.ErrorRaw(string.Format(L["ProjectDeletionFailedTitle"].Value, name), failure, reportClientError: false);
                else if (project.DeletionRequestedAt is not null)
                    Toast.Warning("ProjectDeletionPending", "ProjectDeletionEndedPending", name);
            }
        }
        _deletingProjects = _projects.Where(project => project.DeletionStartedAt is not null)
            .ToDictionary(project => project.Id, project => project.Name);
        _deletingReadKey = CacheKey;
    }

    protected override async Task OnInitializedAsync()
    {
        _statusOptions =
        [
            new((ProjectStatus?)ProjectStatus.Active, L["Active"].Value),
            new((ProjectStatus?)ProjectStatus.Archived, L["Archived"].Value)
        ];
        _sortOptions =
        [
            new(ProjectSortOption.Activity, L["SortByActivity"].Value),
            new(ProjectSortOption.NameAscending, L["SortNameAscending"].Value),
            new(ProjectSortOption.NameDescending, L["SortNameDescending"].Value)
        ];
        Breadcrumb.Set(new BreadcrumbItem(L["Projects"]));
        // MainLayout loads permissions in parallel with route activation, so this
        // page can mount BEFORE Permissions.IsLoaded - capturing _canWrite=false
        // would then strand the "New Project" button as permanently disabled.
        // Subscribe to the change event so the button reactivates the moment
        // permissions land. (The race only bites cold-boot navigations like the
        // ones the E2E suite drives, but the bug is real for users too.)
        Permissions.OnPermissionsChanged += OnPermissionsChanged;
        RefreshCanWrite();
        Cache.Seed<PaginatedResult<ProjectDto>>(CacheKey, ApplyProjects);
        try
        {
            await LoadData();
        }
        catch (HttpRequestException ex) { Logger.LogReadKept(ex, "Projects.OnInitializedAsync"); } // 401 on expired JWT - redirect handled by AuthProvider
        await StartHubAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;

        // R1-66: the user's own favourites and view, kept on the server and cached in this browser.
        _favoriteProjectIds = await Preferences.GetAsync<HashSet<int>>(PreferenceKeys.ProjectFavorites) ?? [];
        var viewMode = await Preferences.GetAsync<string>(PreferenceKeys.ProjectViewMode);
        if (Enum.TryParse<ProjectViewMode>(viewMode, ignoreCase: true, out var parsed))
            _viewMode = parsed;

        StateHasChanged();
    }

    private void OnPermissionsChanged()
    {
        RefreshCanWrite();
        InvokeAsync(StateHasChanged);
    }

    private void RefreshCanWrite() =>
        _canWrite = Permissions.CanWrite(Aetheus.Shared.Components.Auth.ResourceType.Project);

    private async Task StartHubAsync()
    {
        // Left during the initial load (or while the first hub started): no connection is opened after
        // DisposeAsync, it would never be disposed.
        if (_disposed) return;
        try
        {
            var connection = HubFactory.Create("entities");
            _hubConnection = connection;
            connection.On<ResourceType, int, string>("EntityChanged", (type, _, _) => OnEntityChangedAsync(type));
            connection.RejoinOnReconnect(() => InvokeAsync(async () =>
            {
                await connection.InvokeAsync("JoinEntityUpdates", ResourceType.Project);
                await LoadDataAndRender();
            }));
            await connection.StartAsync();
            await connection.InvokeAsync("JoinEntityUpdates", ResourceType.Project);
        }
        catch (Exception ex) when (ExpectedFailures.IsRealtime(ex))
        {
            // best-effort: SignalR is non-critical for the page.
            Logger.LogRealtimeUnavailable(ex, "Projects.StartHubAsync");
        }

        if (_disposed) return;
        try
        {
            var connection = HubFactory.Create("pipelines");
            _pipelineHub = connection;
            connection.On<int, int>("PipelineRunStarted", (_, _) => RequestPipelineReloadAsync());
            connection.On<int, PipelineStatus>("PipelineRunCompleted", (_, _) => RequestPipelineReloadAsync());
            connection.On<int>("PipelineRunCancelled", _ => RequestPipelineReloadAsync());
            connection.On<int, string, string>("ApprovalRequired", (_, _, _) => RequestPipelineReloadAsync());
            connection.On<int, string, string>("ApprovalResolved", (_, _, _) => RequestPipelineReloadAsync());
            connection.RejoinOnReconnect(async () =>
            {
                await connection.InvokeAsync("JoinPipelineUpdatesGroup");
                await LoadDataAndRender();
            });
            await connection.StartAsync();
            await connection.InvokeAsync("JoinPipelineUpdatesGroup");
        }
        catch (Exception ex) when (ExpectedFailures.IsRealtime(ex)) { Logger.LogRealtimeUnavailable(ex, "Projects.StartHubAsync"); /* best-effort: the project list remains usable without live updates */ }
    }

    /// <summary>The live update of the list: a project change (a deletion that starts or ends, recette R-74) reloads it.</summary>
    internal Task OnEntityChangedAsync(ResourceType type) =>
        type == ResourceType.Project ? InvokeAsync(LoadDataAndRender) : Task.CompletedTask;

    private Task RequestPipelineReloadAsync() =>
        InvokeAsync(() => _pipelineReload.RequestAsync(() => InvokeAsync(LoadDataAndRender)));

    private async Task LoadDataAndRender()
    {
        await LoadData();
        StateHasChanged();
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        Permissions.OnPermissionsChanged -= OnPermissionsChanged;
        if (_hubConnection is not null)
        {
            await _hubConnection.LeaveEntityUpdatesAndDisposeAsync(ResourceType.Project);
            _hubConnection = null;
        }
        if (_pipelineHub is not null)
        {
            await _pipelineHub.LeaveBestEffortAsync("LeavePipelineUpdatesGroup");
            await _pipelineHub.DisposeAsync();
            _pipelineHub = null;
        }
    }

    private async Task LoadData()
    {
        await Cache.RevalidateAsync(
            CacheKey,
            FetchAllProjectsAsync,
            ApplyProjects,
            loading => _loading = loading,
            () => InvokeAsync(StateHasChanged));
    }

    private async Task<PaginatedResult<ProjectDto>> FetchAllProjectsAsync()
    {
        var items = await Api.Projects.GetAllProjectsAsync(
            status: _statusFilter,
            sortBy: "name");
        return new PaginatedResult<ProjectDto>
        {
            Items = items,
            TotalCount = items.Count,
            Page = 1,
            PageSize = items.Count
        };
    }

    private IReadOnlyList<ProjectDto> VisibleProjects
    {
        get
        {
            IEnumerable<ProjectDto> query = _projects;
            if (!string.IsNullOrWhiteSpace(_search))
                query = query.Where(project => ProjectSearchMatcher.Matches(_search, project.Name, project.Description));
            if (_favoritesOnly)
                query = query.Where(project => _favoriteProjectIds.Contains(project.Id));

            query = _sortOption switch
            {
                ProjectSortOption.NameAscending => query
                    .OrderByDescending(project => _favoriteProjectIds.Contains(project.Id))
                    .ThenBy(project => project.Name, StringComparer.CurrentCultureIgnoreCase),
                ProjectSortOption.NameDescending => query
                    .OrderByDescending(project => _favoriteProjectIds.Contains(project.Id))
                    .ThenByDescending(project => project.Name, StringComparer.CurrentCultureIgnoreCase),
                _ => query
                    .OrderByDescending(project => _favoriteProjectIds.Contains(project.Id))
                    .ThenByDescending(ActivityAt)
                    .ThenBy(project => project.Name, StringComparer.CurrentCultureIgnoreCase)
            };
            return query.ToList();
        }
    }

    // The last commit is the project's, from any repository its runs cloned; the commit page finds
    // the repository that holds it (or explains that none of the internal ones does).
    private static string GitCommitHref(ProjectDto project) => $"/git-repositories/commits/{project.LastCommitId}";

    private static DateTime ActivityAt(ProjectDto project)
    {
        var activity = project.UpdatedAt;
        if (project.LastCommitAt is { } commitAt && commitAt > activity) activity = commitAt;
        if (project.LastRunAt is { } runAt && runAt > activity) activity = runAt;
        return activity;
    }

    private async Task ApplyFilters()
    {
        await LoadData();
    }

    private bool HasActiveFilter => _statusFilter.HasValue || !string.IsNullOrEmpty(_search) || _favoritesOnly;

    private async Task ClearFilters()
    {
        _search = null;
        _statusFilter = null;
        _favoritesOnly = false;
        await LoadData();
    }

    private void ToggleFavoritesOnly() => _favoritesOnly = !_favoritesOnly;

    private async Task ToggleFavoriteAsync(ProjectDto project)
    {
        if (!_favoriteProjectIds.Add(project.Id))
            _favoriteProjectIds.Remove(project.Id);

        await Preferences.SetAsync(PreferenceKeys.ProjectFavorites, _favoriteProjectIds);
    }

    private async Task SetViewModeAsync(ProjectViewMode mode)
    {
        _viewMode = mode;
        await Preferences.SetAsync(PreferenceKeys.ProjectViewMode, mode.ToString());
    }

    /// <summary>Opens the create-project dialog; reloads the list when a project is created.</summary>
    private async Task OpenCreateDialog()
    {
        var result = await Dialog.OpenAsync<ProjectFormDialog>(
            L["NewProject"],
            new Dictionary<string, object?>(),
            ProjectFormDialog.OmniDialogOptions());
        if (result is ProjectDto created)
        {
            await LoadDataAndRender();
            // A project is only its record until its pipelines exist. Offer the next step, the
            // setup wizard for this project, whose readiness check names each missing prerequisite
            // (repository, runner, environments, libraries, adapters) with its fix.
            var setUp = await Dialog.Confirm(
                string.Format(L["SetUpNewProjectPipelinesConfirm"].Value, created.Name),
                L["ProjectCreated"].Value,
                new OmniConfirmOptions { OkButtonText = L["SetUpPipelines"].Value, CancelButtonText = L["OpenProject"].Value });
            // The secondary button opens the new project; closing the dialog (null) stays on the list.
            if (setUp == true)
                Nav.NavigateTo($"/pipelines/setup?projectId={created.Id}");
            else if (setUp == false)
                Nav.NavigateTo($"/projects/{created.Id}");
        }
    }

    private void OpenProject(int projectId) => Nav.NavigateTo($"/projects/{projectId}");

    private void OnProjectKeyDown(KeyboardEventArgs args, int projectId)
    {
        if (args.Key is "Enter" or " ")
            OpenProject(projectId);
    }

    private static string LastCommitSha(ProjectDto project) =>
        string.IsNullOrWhiteSpace(project.LastCommitSha) ? "-" : project.LastCommitSha;

    /// <summary>Online reads blue (Accent, the Primary colour, recette R-64), offline red, unknown neutral.</summary>
    private static OmniTone ProductionStatusTone(ProjectProductionStatus status) =>
        status switch
        {
            ProjectProductionStatus.Online => OmniTone.Accent,
            ProjectProductionStatus.Offline => OmniTone.Danger,
            _ => OmniTone.Neutral
        };

    /// <summary>
    /// The relative-time component takes an offset. REST payloads reach the page in browser-local time
    /// (the UTC-to-Local converter of JsonOptions, Kind Local), so stamping them UTC shifted every date
    /// by the browser offset and past events read "in 35 min". Each kind keeps its own meaning; an
    /// Unspecified value is the wire UTC.
    /// </summary>
    internal static DateTimeOffset AsOffset(DateTime value) => value.Kind switch
    {
        DateTimeKind.Local => new DateTimeOffset(value),
        _ => new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc))
    };

    /// <summary>The first line of a commit message: the tile shows one line, the title carries the rest.</summary>
    internal static string FirstLine(string message) =>
        message.Split('\n', 2)[0].TrimEnd('\r').Trim();

    private static string TruncateText(string text, int maxLength)
    {
        if (text.Length <= maxLength) return text;
        return string.Concat(text.AsSpan(0, maxLength - 3), "...");
    }

    private enum ProjectSortOption
    {
        Activity,
        NameAscending,
        NameDescending
    }

    private enum ProjectViewMode
    {
        Comfortable,
        Dense
    }
}
