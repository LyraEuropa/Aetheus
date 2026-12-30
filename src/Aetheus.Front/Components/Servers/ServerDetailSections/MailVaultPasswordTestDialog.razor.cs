// SPDX-License-Identifier: EUPL-1.2
using System.Net;

namespace Aetheus.Front.Components.Servers.ServerDetailSections;

/// <summary>
/// Recette R-33: "Tester le mot de passe du coffre" of a mailbox row. The back reads the vault value itself and queues
/// <c>mail-manage auth-test</c>; the dialog follows that task in the live task feed, reads its output once it ends and
/// says Accepté or Refusé from its <c>AUTH</c> line (<see cref="MailTaskOutputParser.ParseAuthTest"/>). A task that
/// printed no answer is said as such with the end of its log, never as accepted or refused. The browser never holds
/// the value.
/// </summary>
public partial class MailVaultPasswordTestDialog : IDisposable
{
    /// <summary>The first mail-manage helper version that has the <c>auth-test</c> sub-command.</summary>
    internal const int MinimumHelperVersion = 7;

    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private LyraDialogService Dialog { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private TaskTrackerService Tracker { get; set; } = default!;
    [Inject] private NotifyHelper Toast { get; set; } = default!;
    [Inject] private ILogger<MailVaultPasswordTestDialog> Logger { get; set; } = default!;

    [Parameter, EditorRequired] public int ServerId { get; set; }
    [Parameter, EditorRequired] public MailAccountDto Account { get; set; } = new();
    /// <summary>The vaults the caller writes (the right the test endpoint takes on the vault).</summary>
    [Parameter] public IReadOnlyList<VaultDto> WritableVaults { get; set; } = [];

    private readonly MailVaultPasswordTestModel _model = new();
    private bool _queuing;
    private bool _running;
    private int? _taskId;
    private bool? _accepted;
    private string? _error;
    private string? _failure;

    internal bool Busy => _queuing || _running;
    internal bool? Accepted => _accepted;

    private IReadOnlyList<LyraOption<int>> VaultOptions => WritableVaults.ToOptions(vault => vault.Id, MailOperationDialog.VaultLabel);

    protected override void OnInitialized()
    {
        if (WritableVaults.Count == 1)
            _model.VaultId = WritableVaults[0].Id;
    }

    private async Task TestAsync()
    {
        if (Busy) return;
        _queuing = true;
        _accepted = null;
        _error = null;
        _failure = null;
        _taskId = null;
        try
        {
            var outcome = await Api.Mail.TestMailAccountVaultPasswordAsync(ServerId, Account.Id,
                new TestMailAccountVaultPasswordRequest { VaultId = _model.VaultId, VaultKey = _model.VaultKey.Trim() });
            if (outcome.Value is { } queued)
            {
                _taskId = queued.TaskId;
                _running = true;
                // The dialog listens to the task feed only while its own test runs (see OnTaskCompleted).
                Tracker.OnTaskCompleted += OnTaskCompleted;
                Toast.Success("TaskQueued");
            }
            else
            {
                _error = outcome.NotFound
                    ? L["MailVaultPasswordTestNotFound"].Value
                    : outcome.StatusCode == HttpStatusCode.BadRequest && !string.IsNullOrWhiteSpace(outcome.ErrorMessage)
                        ? outcome.ErrorMessage
                        : L["ActionFailed"].Value;
            }
        }
        catch (HttpRequestException ex)
        {
            Logger.LogWarning(ex, "Vault password test could not be queued for server {ServerId}", ServerId);
            _error = L["ActionFailed"].Value;
        }
        finally
        {
            _queuing = false;
        }
    }

    /// <summary>Only the end of the test this dialog queued counts; the handler leaves the feed as soon as that answer
    /// arrives, so an idle dialog does not listen to every task of the platform.</summary>
    private void OnTaskCompleted(TaskCompletedNotification notification)
    {
        if (notification.TaskId != _taskId) return;
        Tracker.OnTaskCompleted -= OnTaskCompleted;
        _ = InvokeAsync(() => ReadAnswerAsync(notification));
    }

    private async Task ReadAnswerAsync(TaskCompletedNotification notification)
    {
        var output = await ServerTaskOutputLoader.ReadOrEmptyAsync(Api, notification.TaskId);
        _accepted = MailTaskOutputParser.ParseAuthTest(output);
        _running = false;
        if (_accepted is null)
        {
            var tail = string.Join('\n', output.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(ServerTaskFollower.CauseLines));
            _failure = tail.Length > 0 ? tail : L.Localize(notification.Status);
        }
        StateHasChanged();
    }

    public void Dispose()
    {
        Tracker.OnTaskCompleted -= OnTaskCompleted;
        GC.SuppressFinalize(this);
    }
}

/// <summary>The vault and the key whose value is tested; the value itself never reaches the browser.</summary>
public sealed class MailVaultPasswordTestModel
{
    [Range(1, int.MaxValue, ErrorMessage = "Required")]
    public int VaultId { get; set; }

    [Required(ErrorMessage = "Required")]
    [StringLength(CreateMailAccountWithVaultPasswordRequest.VaultKeyMaxLength)]
    public string VaultKey { get; set; } = CreateMailAccountWithVaultPasswordRequest.DefaultVaultKey;
}
