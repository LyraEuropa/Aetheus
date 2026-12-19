// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Servers.ServerDetailSections;

public partial class ServerSshConfigCard
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;

    /// <summary>The stored snapshot; null until the agent reported one.</summary>
    [Parameter] public SshConfigStatusDto? Status { get; set; }

    /// <summary>One row of the configuration state: the keyword, its value and source, and the tone of its badge (null for a
    /// value shown as plain text, a path).</summary>
    internal sealed record SettingRow(string Name, SshSettingDto Value, OmniTone? Tone);

    internal static IReadOnlyList<SettingRow> Settings(SshConfigDataDto snapshot) =>
    [
        new("PermitRootLogin", snapshot.PermitRootLogin, RootLoginTone(snapshot.PermitRootLogin.Value)),
        new("PasswordAuthentication", snapshot.PasswordAuthentication, PasswordTone(snapshot.PasswordAuthentication.Value)),
        new("AuthorizedKeysFile", snapshot.AuthorizedKeysFile,
            snapshot.AuthorizedKeysFile.Value is null ? OmniTone.Warning : null)
    ];

    /// <summary>R-48: the watched files, grouped under the account that owns them (a file the host does not have is left out).</summary>
    private static IEnumerable<(string User, List<AuthorizedKeysFileDto> Files)> KeyAccounts(SshConfigDataDto snapshot) =>
        snapshot.AuthorizedKeys
            .Where(f => f.State != AuthorizedKeysFileState.Absent)
            .GroupBy(f => f.User, StringComparer.Ordinal)
            .Select(g => (g.Key, g.ToList()));

    /// <summary>R15-6: the authorized_keys files the agent cannot read, said once above the accounts.</summary>
    internal static List<string> UnreadableKeyFiles(SshConfigDataDto snapshot) =>
        [.. snapshot.AuthorizedKeys.Where(f => f.State == AuthorizedKeysFileState.Unreadable).Select(f => f.Path).Distinct(StringComparer.Ordinal)];

    /// <summary>R15-6: the changes grouped by the report that brought them (one detection instant), most recent first.</summary>
    internal static IEnumerable<(DateTime At, List<SshConfigChangeDto> Changes)> ChangeGroups(IEnumerable<SshConfigChangeDto> changes) =>
        changes
            .GroupBy(c => c.DetectedAt)
            .OrderByDescending(g => g.Key)
            .Select(g => (g.Key, g.ToList()));

    private string SettingText(SshSettingDto setting) => setting.Value ?? L["SshUnknown"];

    /// <summary>Where a known value is set (or that it is OpenSSH's default); nothing for an unknown value, whose reason is
    /// the single notice above the list.</summary>
    private string SourceText(SshSettingDto setting)
    {
        if (setting.Value is null) return string.Empty;
        var source = setting.Source == "default" ? L["SshDefaultSource"].Value : setting.Source ?? string.Empty;
        return setting.OverriddenInMatch ? $"{source} {L["SshAlsoInMatch"]}" : source;
    }

    /// <summary>R15-6: the one notice for every setting the agent could not establish, with the remedy; null when all are
    /// known.</summary>
    private string? UnknownSettingsNotice(SshConfigDataDto snapshot)
    {
        if (snapshot.PermitRootLogin.Value is not null && snapshot.PasswordAuthentication.Value is not null
            && snapshot.AuthorizedKeysFile.Value is not null)
        {
            return snapshot.UnreadableFiles.Count > 0
                ? string.Format(L["SshUnreadableConfigFiles"], string.Join(", ", snapshot.UnreadableFiles))
                : null;
        }

        return snapshot.UnreadableFiles.Count > 0
            ? string.Format(L["SshUnknownSettingsNotice"], string.Join(", ", snapshot.UnreadableFiles))
            : L["SshUnknownSettingsNoFileNotice"].Value;
    }

    /// <summary>R15-6: the change worded in the reader's language from its neutral form; a change stored before the form
    /// existed, or of a code this page does not know, keeps the sentence it was stored with.</summary>
    internal string ChangeText(SshConfigChangeDto change)
    {
        if (string.IsNullOrEmpty(change.Code)) return change.Message;
        var template = L["SshChange" + change.Code];
        return template.ResourceNotFound ? change.Message : string.Format(template.Value, [.. change.Args]);
    }

    /// <summary>R-50 and R15-6: the last report and the reference dates on one line.</summary>
    private string FooterText()
    {
        var status = Status!;
        var reference = string.Format(L["SshObservedSince"], status.BaselineAt.ToString("g"), status.ObservedAt.ToString("g"));
        var last = status.LastReportedAt is { } at
            ? string.Format(L["SshLastReport"], at.ToString("g"), RelativeTime.FormatAgo(L, at, Clock))
            : L["SshLastReportUnknown"].Value;
        return $"{last} {reference}";
    }

    internal static OmniTone RootLoginTone(string? value) => value switch
    {
        null => OmniTone.Warning,
        "yes" => OmniTone.Danger,
        "no" => OmniTone.Success,
        _ => OmniTone.Neutral
    };

    internal static OmniTone PasswordTone(string? value) => value switch
    {
        null => OmniTone.Warning,
        "yes" => OmniTone.Warning,
        _ => OmniTone.Success
    };

    internal static OmniTone ChangeTone(string severity) => severity switch
    {
        "Critical" => OmniTone.Danger,
        "Warning" => OmniTone.Warning,
        _ => OmniTone.Neutral
    };

    private string ChangeSeverityText(string severity) => severity switch
    {
        "Critical" => L["SshChangeCritical"],
        "Warning" => L["SshChangeWarning"],
        _ => L["SshChangeInfo"]
    };
}
