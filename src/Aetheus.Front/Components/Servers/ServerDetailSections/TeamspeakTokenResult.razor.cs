// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Servers.ServerDetailSections;

/// <summary>
/// Shows the privilege keys of the token command this page launched, once its task has ended. A token command
/// launched elsewhere is not shown: nobody asked for its keys here.
/// </summary>
public partial class TeamspeakTokenResult
{
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private NotifyHelper Toast { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    [Parameter, EditorRequired] public int ServerId { get; set; }

    private bool _expected;
    private IReadOnlyList<string>? _keys;

    /// <summary>The page is about to ask TeamSpeak for its privilege keys.</summary>
    public void Expect()
    {
        _expected = true;
        _keys = null;
        StateHasChanged();
    }

    /// <summary>The page could not queue the command: no keys will come.</summary>
    public void Forget() => _expected = false;

    public async Task HandleTaskCompletedAsync(TaskCompletedNotification notification)
    {
        if (!_expected || notification.ServerId != ServerId
            || !notification.TaskName.StartsWith(TeamspeakQueryCommands.TokenTaskPrefix, StringComparison.Ordinal))
            return;
        _expected = false;
        // A failed command is told by the follower, with the end of its log.
        if (notification.Status != TaskExecutionStatus.Success) return;
        var serverId = ServerId;
        try
        {
            var lines = await Api.Teamspeak.GetTeamspeakTokenResultAsync(serverId, notification.TaskId);
            if (serverId == ServerId) _keys = KeysOf(lines);
        }
        catch (HttpRequestException)
        {
            Toast.Error("Error", "TaskOutputUnavailable");
        }
        StateHasChanged();
    }

    // ServerQuery answers with the keys on one line, separated by pipes, between its own status lines.
    internal static IReadOnlyList<string> KeysOf(IEnumerable<TaskLogDto> lines) =>
        lines.SelectMany(line => line.Message.Split(['\n', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(part => part.StartsWith("token=", StringComparison.Ordinal))
            .ToList();

    private void Close() => _keys = null;
}
