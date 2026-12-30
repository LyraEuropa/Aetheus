// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;

namespace Aetheus.Back.Components.Tasks;

/// <summary>
/// F-001: <c>ServerTask.EnvironmentVariables</c> can carry vault secrets and is therefore
/// encrypted at rest (AES-256-GCM via <see cref="IEncryptionService"/>). Legacy rows written
/// before the cutover are plaintext JSON - a stored value starting with '{' is read as-is,
/// while encrypted payloads are base64 of a version-prefixed blob (never starts with '{').
/// </summary>
internal static class TaskEnvProtection
{
    internal const string EmptyEnv = "{}";

    internal static string Protect(IEncryptionService encryption, string envJson)
    {
        ArgumentNullException.ThrowIfNull(encryption);
        return string.IsNullOrWhiteSpace(envJson) || envJson == EmptyEnv
            ? EmptyEnv
            : encryption.EncryptValue(envJson);
    }

    internal static string Unprotect(IEncryptionService encryption, string stored)
    {
        ArgumentNullException.ThrowIfNull(encryption);
        return string.IsNullOrWhiteSpace(stored) || stored.StartsWith('{')
            ? stored
            : encryption.DecryptValue(stored);
    }

    /// <summary>The stored environment, or null when this value cannot be decrypted (written under another key, damaged).
    /// A control plane with no key configured still throws: that is not the fault of one task.</summary>
    internal static string? TryUnprotect(IEncryptionService encryption, string stored)
    {
        try
        {
            return Unprotect(encryption, stored);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }
}
