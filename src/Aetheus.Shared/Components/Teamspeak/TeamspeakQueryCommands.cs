// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Teamspeak;

/// <summary>
/// What a raw ServerQuery command answers with, for whoever decides who may read its log (the backend) or
/// whether its answer may be masked (the agent).
/// </summary>
public static class TeamspeakQueryCommands
{
    /// <summary>The start of the commands that list, create or delete a privilege key.</summary>
    public const string TokenPrefix = "token";

    /// <summary>The start of the names of the tasks running such a command.</summary>
    public const string TokenTaskPrefix = "TeamSpeak - token";

    /// <summary>The command whose answer is the whole server configuration, to be given back as it came: masking a
    /// part of it would make the snapshot useless.</summary>
    public const string SnapshotCreate = "serversnapshotcreate";

    /// <summary>The start of the names of the tasks that take or deploy a snapshot.</summary>
    public const string SnapshotTaskPrefix = "TeamSpeak - snapshot";

    /// <summary>What replaces, in the readable command of a task, a command carrying a secret that a TeamSpeak endpoint
    /// built: the password of a channel or of the server, whose answer is ordinary, or a privilege key or a snapshot,
    /// whose task name restricts the log.</summary>
    public const string Redacted = "(redacted - sensitive ServerQuery)";

    /// <summary>The same for a raw command, queued under a free name: nothing left in the task tells what it answers, so
    /// it is never an <see cref="Ordinary"/> one.</summary>
    public const string RedactedRaw = "(redacted - raw ServerQuery)";

    /// <summary>The commands whose answer holds no secret beyond what <see cref="TeamspeakSecretText"/> masks. Any
    /// other command, a new one included, has its log kept for the server's administrators.</summary>
    public static readonly string[] Ordinary =
    [
        Redacted, "clientkick ", "banadd ", "clientmove ", "clientpoke ", "clientinfo ", "servergrouplist",
        "servergroupaddclient ", "servergroupdelclient ", "serverinfo", "complainlist", "complaindelall ",
        "complaindel ", "bandel ", "banlist", "channelcreate ", "channeledit ", "channeldelete ", "serveredit ",
        "sendtextmessage "
    ];

    /// <summary>The answer must leave the agent as it is: a new privilege key exists nowhere else, and a masked
    /// snapshot cannot be deployed. The backend stores the first masked and restricts the log of both.</summary>
    public static bool AnswersWithTheRequestedSecret(string command) =>
        command.StartsWith(TokenPrefix, StringComparison.OrdinalIgnoreCase)
        || command.StartsWith(SnapshotCreate, StringComparison.OrdinalIgnoreCase);
}
