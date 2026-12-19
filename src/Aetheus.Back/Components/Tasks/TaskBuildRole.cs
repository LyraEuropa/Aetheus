// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;

namespace Aetheus.Back.Components.Tasks;

/// <summary>
/// R-30: tells, from what the control plane persisted for a pending task, whether the agent will run it
/// under its single local build lease. The agent takes that lease for a host shell step whose environment
/// carries <c>AETHEUS_EXECUTION_ROLE=build</c> (set by <c>PipelineStepTaskDispatcher</c> from the stage's
/// <c>execution_role</c>) or whose command is a Docker build. Only the first is known here: a Docker build
/// command in a step without the role stays claimable and the agent's bounded lease wait hands it back.
/// </summary>
internal static class TaskBuildRole
{
    internal const string ExecutionRoleVariable = "AETHEUS_EXECUTION_ROLE";
    internal const string BuildRole = "build";

    /// <summary>
    /// True when <paramref name="storedEnvironment"/> (the row's <c>EnvironmentVariables</c>, encrypted or
    /// legacy plaintext) declares the build role. An encrypted value with no encryption service to read it,
    /// or a malformed one, is not known to be build work and stays claimable.
    /// </summary>
    internal static bool DeclaresBuildRole(string? storedEnvironment, IEncryptionService? encryption)
    {
        if (string.IsNullOrWhiteSpace(storedEnvironment) || storedEnvironment == TaskEnvProtection.EmptyEnv)
            return false;
        if (!storedEnvironment.StartsWith('{') && encryption is null)
            return false;

        var json = encryption is null
            ? storedEnvironment
            : TaskEnvProtection.Unprotect(encryption, storedEnvironment);
        try
        {
            var environment = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return environment is not null
                && environment.TryGetValue(ExecutionRoleVariable, out var role)
                && string.Equals(role?.Trim(), BuildRole, StringComparison.OrdinalIgnoreCase);
        }
        // Malformed env JSON in legacy rows is read as an empty env by the claim's mapping too.
        catch (JsonException)
        {
            return false;
        }
    }
}
