// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Servers.ServerDetailSections;

/// <summary>
/// Recette R-80: the Docker section's host-access tab. It lists the containers the containers tab counts in its
/// warning (<see cref="DockerContainerSecurity.CanReachHost"/>), with the comment a server administrator keeps
/// on each. The container list belongs to the parent (heartbeats); the comments are read once from the API and
/// joined by container name.
/// </summary>
public partial class DockerHostAccessTab
{
    /// <summary>The tab's slug in the Docker section's <c>?tab=</c> query (written literally there, as UrlSyncedTabsAuditTests
    /// requires), used by the containers tab's warning to lead here.</summary>
    public const string Slug = "host-access";

    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private NotifyHelper Toast { get; set; } = default!;
    [Inject] private OmniDialogService Dialog { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    [Parameter, EditorRequired] public int ServerId { get; set; }

    [Parameter, EditorRequired] public IReadOnlyList<DockerContainerDto> Containers { get; set; } = [];

    /// <summary>Editing a comment takes Server.Admin on the backend, like the other Docker admin actions; without it
    /// the comments are read-only.</summary>
    [Parameter] public bool CanAdmin { get; set; }

    private Dictionary<string, string> _comments = new(StringComparer.Ordinal);
    private bool _loadFailed;

    internal sealed record HostAccessRow(string Name, string Project, string Image, string Comment, string RiskText, DockerContainerDto Container);

    private bool _notesRequested;

    /// <summary>The Docker section renders every tab panel, so this tab is initialized on every visit of the section and
    /// again when the agent is offline. The comments are read only once there is a container to list: a server where no
    /// container can reach the host sends no request for them.</summary>
    protected override Task OnParametersSetAsync()
    {
        if (_notesRequested || !Containers.Any(DockerContainerSecurity.CanReachHost))
            return Task.CompletedTask;
        _notesRequested = true;
        return LoadNotesAsync();
    }

    private async Task LoadNotesAsync()
    {
        try
        {
            var notes = await Api.Servers.GetDockerContainerNotesAsync(ServerId);
            _comments = notes.ToDictionary(n => n.ContainerName, n => n.Comment, StringComparer.Ordinal);
            _loadFailed = false;
        }
        catch (HttpRequestException)
        {
            _loadFailed = true;
        }
    }

    private List<HostAccessRow> Rows => [.. Containers
        .Where(DockerContainerSecurity.CanReachHost)
        .OrderBy(c => c.Name, StringComparer.Ordinal)
        .Select(c => new HostAccessRow(c.Name, c.Project, c.Image,
            _comments.GetValueOrDefault(c.Name, string.Empty), RiskText(c), c))];

    private string RiskText(DockerContainerDto container)
    {
        var labels = new List<string>();
        if (container.Risks.HasFlag(DockerContainerRisks.Privileged)) labels.Add(L["DockerRiskPrivileged"]);
        if (container.Risks.HasFlag(DockerContainerRisks.DockerSocket)) labels.Add(L["DockerRiskDockerSocket"]);
        if (container.Risks.HasFlag(DockerContainerRisks.HostPid)) labels.Add(L["DockerRiskHostPid"]);
        if (container.Risks.HasFlag(DockerContainerRisks.HostNetwork)) labels.Add(L["DockerRiskHostNetwork"]);
        if (container.Risks.HasFlag(DockerContainerRisks.DangerousCapabilities))
            labels.Add(L["DockerRiskCapabilities", container.DangerousCapabilities]);
        return string.Join(", ", labels);
    }

    private async Task EditNoteAsync(HostAccessRow row)
    {
        var result = await Dialog.OpenAsync<DockerContainerNoteDialog>(
            L["DockerContainerNoteEdit"].Value,
            new Dictionary<string, object?>
            {
                { nameof(DockerContainerNoteDialog.ContainerName), row.Name },
                { nameof(DockerContainerNoteDialog.Comment), row.Comment }
            },
            new OmniDialogOptions { Width = "36rem", AutoFocusFirstElement = false });
        if (result is not DockerContainerNoteDialogResult edited) return;

        var comment = edited.Comment.Trim();
        var request = new DockerContainerNoteSaveRequest { ContainerName = row.Name, Comment = comment };
        if (await Api.Servers.SaveDockerContainerNoteAsync(ServerId, request))
        {
            if (comment.Length == 0) _comments.Remove(row.Name);
            else _comments[row.Name] = comment;
            Toast.Success("Docker", "DockerContainerNoteSaved");
        }
        else
        {
            Toast.Error("Docker", "DockerContainerNoteSaveFailed");
        }
    }
}
