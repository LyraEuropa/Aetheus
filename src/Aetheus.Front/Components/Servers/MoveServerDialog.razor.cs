// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Front.Components.Servers;

/// <summary>
/// ORG25-3: a site administrator moves a server, active or retired, to another organization. The server is asked first what
/// the move would meet: with something in the way, it is listed and nothing can be sent; otherwise the dialog says what
/// follows and what stays. Closes with true once the server has moved.
/// </summary>
public partial class MoveServerDialog
{
    [Parameter, EditorRequired] public int ServerId { get; set; }
    [Parameter, EditorRequired] public string ServerName { get; set; } = string.Empty;

    /// <summary>The organization it is in today.</summary>
    [Parameter, EditorRequired] public int OrganizationId { get; set; }

    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private LyraDialogService Dialog { get; set; } = default!;
    [Inject] private NotifyHelper Toast { get; set; } = default!;
    [Inject] private ActiveOrganizationService Organizations { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    private int? _targetId;
    private ServerMovePreviewDto? _preview;
    private string? _error;
    private bool _loading;
    private bool _busy;

    /// <summary>Opens the dialog: the server page's menu and the retired servers list share this entry point. True when the
    /// server moved.</summary>
    internal static async Task<bool> OpenAsync(
        LyraDialogService dialog, IStringLocalizer<AppStrings> localizer, int serverId, string serverName, int organizationId) =>
        await dialog.OpenAsync<MoveServerDialog>(
            localizer["MoveServer"],
            new Dictionary<string, object?>
            {
                { nameof(ServerId), serverId },
                { nameof(ServerName), serverName },
                { nameof(OrganizationId), organizationId }
            },
            new LyraDialogOptions { Width = "560px", CloseDialogOnOverlayClick = false, AutoFocusFirstElement = false }) is true;

    private string CurrentOrganizationName =>
        Organizations.Available.FirstOrDefault(organization => organization.Id == OrganizationId)?.Name ?? string.Empty;

    private IReadOnlyList<LyraOption<int?>> TargetOptions =>
        Organizations.Available.Where(organization => organization.Id != OrganizationId)
            .ToOptions(organization => (int?)organization.Id, organization => organization.Name);

    internal bool CanSubmit => !_busy && !_loading && _preview is { Blockers.Count: 0 };

    /// <summary>One line per kind of blocker: "Projects: Shop, Blog".</summary>
    internal IEnumerable<string> BlockerLines =>
        (_preview?.Blockers ?? []).GroupBy(blocker => blocker.Kind).OrderBy(group => group.Key).Select(group => string.Format(
            L[$"ServerMoveBlocker_{group.Key}"],
            string.Join(", ", group.Select(blocker => string.IsNullOrEmpty(blocker.ProjectName)
                ? blocker.Name
                : $"{blocker.Name} ({blocker.ProjectName})"))));

    private async Task ReadPreviewAsync()
    {
        (_preview, _error, _loading) = (null, null, _targetId is not null);
        if (_targetId is not { } target) return;
        try
        {
            var answer = await Api.Servers.PreviewServerMoveAsync(ServerId, target);
            // Another organization was chosen meanwhile: its own answer counts.
            if (_targetId != target) return;
            _preview = answer.Value;
            _error = answer.IsSuccess ? null : Reason(answer);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            if (_targetId == target) _error = L["MoveServerFailed"];
        }
        finally
        {
            if (_targetId == target) _loading = false;
        }
    }

    internal async Task SubmitAsync()
    {
        if (!CanSubmit || _preview is not { } preview) return;
        _busy = true;
        try
        {
            var answer = await Api.Servers.MoveServerAsync(ServerId, preview.OrganizationId);
            if (answer.IsSuccess)
            {
                Toast.Success("MoveServer", "MoveServerDone", ServerName, preview.OrganizationName);
                Dialog.Close(true);
                return;
            }
            // Something began to use it since the preview: the list is read again and says what.
            if (answer.ErrorCode == ServerMoveRefusalCodes.InUse)
                await ReadPreviewAsync();
            else
                (_preview, _error) = (null, Reason(answer));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            (_preview, _error) = (null, L["MoveServerFailed"]);
        }
        finally
        {
            _busy = false;
        }
    }

    private string Reason<TValue>(ApiOutcome<TValue, ApiError> answer) where TValue : class =>
        ApiErrorCodeText.Describe(answer.ErrorCode, L) ?? L["MoveServerFailed"];

    private void Cancel() => Dialog.Close(false);
}
