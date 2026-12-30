// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;

namespace Aetheus.Back.Components.Tasks;

/// <summary>
/// The role a pending task carries in the environment the control plane persisted for it
/// (<c>AETHEUS_EXECUTION_ROLE</c>, set by <c>PipelineStepTaskDispatcher</c> from the stage's <c>execution_role</c>).
/// R-30: a host shell step of role <see cref="Build"/> runs under the agent's single local build lease, as a Docker build
/// does. Only the role is known here: a Docker build command in a step without it stays claimable and the agent's bounded
/// lease wait hands it back. D21-27: <see cref="Deploy"/> is read here only for a step dispatched before
/// <c>PipelineStepRun.IsDeployment</c> existed.
/// </summary>
internal static class TaskExecutionRole
{
    internal const string ExecutionRoleVariable = "AETHEUS_EXECUTION_ROLE";
    internal const string Build = "build";
    internal const string Deploy = "deploy";

    /// <summary>
    /// True when <paramref name="storedEnvironment"/> (the row's <c>EnvironmentVariables</c>, encrypted or
    /// legacy plaintext) declares <paramref name="expectedRole"/>. An encrypted value with no encryption service to read it,
    /// one that cannot be decrypted, or a malformed one, declares no role: thrown here, it would refuse every claim of the
    /// server. <see cref="TaskService"/> fails that task once claimed, so it never runs with its role unread.
    /// </summary>
    internal static bool Declares(string? storedEnvironment, string expectedRole, IEncryptionService? encryption)
    {
        if (string.IsNullOrWhiteSpace(storedEnvironment) || storedEnvironment == TaskEnvProtection.EmptyEnv)
            return false;
        if (!storedEnvironment.StartsWith('{') && encryption is null)
            return false;

        var json = encryption is null
            ? storedEnvironment
            : TaskEnvProtection.TryUnprotect(encryption, storedEnvironment);
        if (json is null)
            return false;
        try
        {
            var environment = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return environment is not null
                && environment.TryGetValue(ExecutionRoleVariable, out var role)
                && string.Equals(role?.Trim(), expectedRole, StringComparison.OrdinalIgnoreCase);
        }
        // Malformed env JSON in legacy rows is read as an empty env by the claim's mapping too.
        catch (JsonException)
        {
            return false;
        }
    }
}
