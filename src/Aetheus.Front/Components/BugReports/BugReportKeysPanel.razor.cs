// SPDX-License-Identifier: EUPL-1.2
using System.Net.Http;

namespace Aetheus.Front.Components.BugReports;

public partial class BugReportKeysPanel
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private NotifyHelper Toast { get; set; } = default!;
    [Inject] private OmniDialogService Dialog { get; set; } = default!;
    [Inject] private ClipboardService Clipboard { get; set; } = default!;
    [Inject] private BusyVeil Veil { get; set; } = default!;
    [Inject] private ILogger<BugReportKeysPanel> Logger { get; set; } = default!;

    [Parameter, EditorRequired] public int ProjectId { get; set; }

    private List<BugReportKeyDto> _keys = [];
    private readonly NewKeyModel _form = new();
    private bool _loading = true;
    private bool _creating;
    private int? _loadedProjectId;

    /// <summary>The plaintext key, shown exactly once right after its creation, then dismissed for good.</summary>
    private string? _revealedKey;

    private sealed class NewKeyModel
    {
        [Required]
        [StringLength(BugReportLimits.MaxKeyNameLength, MinimumLength = 1)]
        public string Name { get; set; } = string.Empty;
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_loadedProjectId == ProjectId) return;
        _loadedProjectId = ProjectId;
        _revealedKey = null;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        var projectId = ProjectId;
        _loading = true;
        try
        {
            var keys = await Api.BugReports.GetKeysAsync(projectId);
            if (ProjectId == projectId) _keys = keys;
        }
        catch (HttpRequestException ex)
        {
            Logger.LogReadKept(ex, "BugReportKeysPanel.LoadAsync");
            _keys = [];
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task CreateAsync()
    {
        _creating = true;
        try
        {
            var created = await Api.BugReports.CreateKeyAsync(ProjectId, new CreateBugReportKeyRequest { Name = _form.Name });
            if (created is null)
            {
                Toast.Error("BugReportKeyCreateFailed", "BugReportKeyCreateFailed");
                return;
            }

            _revealedKey = created.PlaintextKey;
            _form.Name = string.Empty;
            Toast.Success("BugReportKeyCreated", "BugReportKeyCreated");
            await LoadAsync();
        }
        finally
        {
            _creating = false;
        }
    }

    private Task CopyRevealedAsync() =>
        _revealedKey is null ? Task.CompletedTask : Clipboard.CopyAsync(_revealedKey, L["CopiedToClipboard"]);

    private void DismissReveal() => _revealedKey = null;

    private async Task RevokeAsync(BugReportKeyDto key)
    {
        var confirmed = await Dialog.Confirm(
            string.Format(L["BugReportKeyRevokeConfirm"].Value, key.Name), L["BugReportKeyRevoke"].Value,
            new OmniConfirmOptions { Destructive = true, OkButtonText = L["BugReportKeyRevoke"].Value, CancelButtonText = L["GoBack"].Value });
        if (confirmed != true) return;

        await Veil.RunAsync(async () =>
        {
            var status = await Api.BugReports.RevokeKeyAsync(ProjectId, key.Id);
            if (status.Success)
            {
                Toast.Success("BugReportKeyRevokedTitle", "BugReportKeyRevokedTitle");
                await LoadAsync();
            }
            else
            {
                Toast.Error("BugReportKeyRevokeFailed", "BugReportKeyRevokeFailed");
            }
        });
    }

    private static OmniTone KeyTone(BugReportKeyDto key) => key.RevokedAt is null ? OmniTone.Success : OmniTone.Neutral;
}
