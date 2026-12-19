// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Artifacts;

public partial class ArtifactDetail : IAsyncDisposable
{
    [Inject] private ILogger<ArtifactDetail> Logger { get; set; } = default!;
    [Inject] private HubConnectionFactory HubFactory { get; set; } = default!;
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private IJSRuntime Js { get; set; } = default!;
    [Inject] private ClipboardService Clipboard { get; set; } = default!;
    [Inject] private ProjectNavContextService ProjectNav { get; set; } = default!;
    [Inject] private BreadcrumbService Breadcrumb { get; set; } = default!;

    [Parameter] public int ArtifactId { get; set; }

    private PipelineArtifactDto? _artifact;
    private int? _loadedArtifactId;
    private bool _loading;
    private bool _downloading;
    private HubConnection? _releasesHub;
    private bool _disposed;
    private int? _releasesProjectId;

    // The Distribution panel groups where the artifact went (releases / environment / project).
    // Hide it entirely when the artifact has none of those, so we never render an empty panel.
    private bool HasDistribution =>
        _artifact is not null &&
        (_artifact.Releases.Count > 0 || !string.IsNullOrEmpty(_artifact.EnvironmentName) || _artifact.ProjectId.HasValue);

    protected override async Task OnParametersSetAsync()
    {
        if (_loadedArtifactId == ArtifactId) return;
        _loadedArtifactId = ArtifactId;
        var artifactId = ArtifactId;
        _loading = true;
        PipelineArtifactDto? artifact;
        try { artifact = await Api.ServerTools.GetArtifactAsync(artifactId); }
        catch (HttpRequestException) { artifact = null; }
        if (ArtifactId != artifactId) return;
        _artifact = artifact;
        if (_artifact?.ProjectId is not null)
            ProjectNav.Set(_artifact.ProjectId.Value);
        ReassertBreadcrumb();
        _loading = false;
        await FollowReleasesAsync(_artifact?.ProjectId);
    }

    // O-20: the releases of this artifact change status while the page is open (Building -> Published -> Deployed,
    // promoted, restored), and a new release may take it. The back pushes both to the project's release group.
    private async Task FollowReleasesAsync(int? projectId)
    {
        // Left during the initial load: no connection is opened after DisposeAsync (it would never be disposed).
        if (_disposed) return;
        if (_releasesProjectId == projectId) return;
        await StopReleasesHubAsync();
        if (_disposed || projectId is not { } id) return;
        _releasesProjectId = id;
        try
        {
            var hub = HubFactory.Create("releases");
            _releasesHub = hub;
            hub.On<ReleaseDto>("ReleaseStatusChanged", release => InvokeAsync(() => OnReleaseStatusChanged(release)));
            hub.On<ReleaseDto>("ReleaseCreated", release => InvokeAsync(() => OnReleaseCreatedAsync(release)));
            hub.RejoinOnReconnect(() => InvokeAsync(async () =>
            {
                await hub.InvokeAsync("JoinProjectGroup", id);
                await ReadArtifactAgainAsync();
            }));
            await hub.StartAsync();
            await hub.InvokeAsync("JoinProjectGroup", id);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException
            or Microsoft.AspNetCore.SignalR.HubException)
        {
            // Hub unavailable: the page keeps the releases it loaded.
            Logger.LogRealtimeUnavailable(ex, "ArtifactDetail.FollowReleasesAsync");
        }
    }

    /// <summary>A release of this artifact changed status: its badge takes the pushed status, without a read.</summary>
    internal void OnReleaseStatusChanged(ReleaseDto release)
    {
        if (_artifact is null || !_artifact.Releases.Exists(r => r.Id == release.Id)) return;
        _artifact = _artifact with
        {
            Releases = [.. _artifact.Releases.Select(r => r.Id == release.Id ? r with { Status = release.Status, Version = release.Version } : r)]
        };
        StateHasChanged();
    }

    /// <summary>A release was created in the artifact's project: the artifact is read again, it may be the one taken.</summary>
    internal Task OnReleaseCreatedAsync(ReleaseDto release) =>
        _artifact is not null && release.ProjectId == _artifact.ProjectId ? ReadArtifactAgainAsync() : Task.CompletedTask;

    private async Task ReadArtifactAgainAsync()
    {
        var artifactId = ArtifactId;
        try
        {
            var fresh = await Api.ServerTools.GetArtifactAsync(artifactId);
            if (fresh is null || ArtifactId != artifactId) return;
            _artifact = fresh;
            StateHasChanged();
        }
        catch (HttpRequestException ex)
        {
            // Keep the artifact shown; the next push or visit reads it again.
            Logger.LogReadKept(ex, "ArtifactDetail.ReadArtifactAgainAsync");
        }
    }

    private async Task StopReleasesHubAsync()
    {
        var hub = _releasesHub;
        var projectId = _releasesProjectId;
        _releasesHub = null;
        _releasesProjectId = null;
        if (hub is null) return;
        if (projectId is { } id)
        {
            try { await hub.InvokeAsync("LeaveProjectGroup", id); }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException
                or Microsoft.AspNetCore.SignalR.HubException)
            {
                // Leaving the group is best effort: the connection is disposed just below anyway.
                Logger.LogRealtimeUnavailable(ex, "ArtifactDetail.StopReleasesHubAsync");
            }
        }
        await hub.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await StopReleasesHubAsync();
        GC.SuppressFinalize(this);
    }

    private void ReassertBreadcrumb()
    {
        if (_artifact is null) return;
        var current = new BreadcrumbItem(_artifact.Name);
        if (_artifact.ProjectId is { } projectId)
        {
            Breadcrumb.Set(
                new BreadcrumbItem(L["Projects"], "/projects"),
                new BreadcrumbItem(_artifact.ProjectName ?? $"{L["Project"]} #{projectId}", $"/projects/{projectId}/overview"),
                new BreadcrumbItem(L["Artifacts"], $"/projects/{projectId}/artifacts"),
                current);
            return;
        }
        Breadcrumb.Set(new BreadcrumbItem(L["Artifacts"]), current);
    }

    private async Task DownloadAsync()
    {
        if (_artifact is null || _downloading) return;
        _downloading = true;
        try
        {
            var stream = await Api.ServerTools.DownloadArtifactAsync(_artifact.Id);
            if (stream is not null)
            {
                using var streamRef = new DotNetStreamReference(stream);
                await Js.InvokeVoidAsync("downloadFileFromStream", $"{_artifact.Name}.zip", streamRef);
            }
        }
        finally
        {
            _downloading = false;
        }
    }

    private Task CopyPathAsync() =>
        _artifact is null ? Task.CompletedTask : Clipboard.CopyAsync(_artifact.FilePath, _artifact.FilePath);

    private Task CopyChecksumAsync() =>
        string.IsNullOrEmpty(_artifact?.Sha256) ? Task.CompletedTask : Clipboard.CopyAsync(_artifact.Sha256, _artifact.Sha256);

    private static OmniTone GetRetentionBadge(ArtifactRetentionPolicy policy) => policy switch
    {
        ArtifactRetentionPolicy.Released => OmniTone.Success,
        ArtifactRetentionPolicy.Deployed => OmniTone.Warning,
        _ => OmniTone.Neutral
    };

    private static string BranchHref(BranchLinkDto branch) => $"/git-repositories/branches/{branch.Id}";

    private string BranchHref(string branchName) => _artifact?.SourceRepositoryId is { } repositoryId
        ? $"/git-repositories/{repositoryId}?tab=branches&branch={Uri.EscapeDataString(branchName)}"
        : $"/git-repositories?projectId={_artifact?.ProjectId}";

    private string CommitHref(CommitLinkDto commit) => _artifact?.SourceRepositoryId is { } repositoryId
        ? $"/git-repositories/{repositoryId}/commits/{Uri.EscapeDataString(commit.Sha)}"
        : $"/git-repositories/commits/{commit.Id}";

    private string CommitHref(string commitHash) => _artifact?.SourceRepositoryId is { } repositoryId
        ? $"/git-repositories/{repositoryId}?tab=commits&search={Uri.EscapeDataString(commitHash)}"
        : $"/git-repositories?projectId={_artifact?.ProjectId}";
}
