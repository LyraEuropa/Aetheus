// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;

namespace Aetheus.Back.Components.Tasks;

/// <summary>
/// How the target of an operation queued through the generic endpoint is stored and audited. A raw ServerQuery
/// line can carry a secret (a privilege key to delete, a password to set, a snapshot): it then travels in the
/// encrypted environment, as the TeamSpeak endpoints already send it, and only its first word is audited.
/// </summary>
internal sealed record SealedOperationTarget(string Command, string EnvironmentVariables, string Audited)
{
    /// <summary>The variable the agent reads the command from, in preference to the task's target.</summary>
    internal const string QueryCommandVariable = "TEAMSPEAK_QUERY_CMD";

    internal static SealedOperationTarget Of(IEncryptionService encryption, OperationKind operation, string target)
    {
        // TeamSpeak runs a command whatever the spaces before it: they are dropped, so they cannot hide its first word.
        var command = target.Trim();
        if (operation != OperationKind.TeamspeakServerQuery || !CarriesSecret(command))
            return new SealedOperationTarget(target, TaskEnvProtection.EmptyEnv, target);
        var environment = JsonSerializer.Serialize(new Dictionary<string, string> { [QueryCommandVariable] = command });
        return new SealedOperationTarget(
            TeamspeakQueryCommands.RedactedRaw, TaskEnvProtection.Protect(encryption, environment), command.Split(' ', 2)[0]);
    }

    private static bool CarriesSecret(string command) =>
        command.StartsWith("serversnapshotdeploy", StringComparison.OrdinalIgnoreCase)
        || !string.Equals(TeamspeakSecretText.Mask(command), command, StringComparison.Ordinal);
}
