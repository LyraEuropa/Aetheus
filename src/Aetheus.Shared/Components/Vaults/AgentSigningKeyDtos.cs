// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Vaults;

/// <summary>The vault secrets the agent release signing key pair lives in (ADR-063). The private one is read by the
/// <c>sign-agent-release</c> function; the public entry is stored too so it can be read again, the vault being the
/// only store of this pair.</summary>
public static class AgentSigningVaultKeys
{
    public const string PrivateKey = "AGENT_SIGNING_PRIVATE_KEY";
    public const string PublicKey = "AGENT_SIGNING_PUBLIC_KEY";
}

/// <summary>Generates the agent release signing key pair server-side and stores it in the vault.</summary>
public sealed record GenerateAgentSigningKeyRequest
{
    /// <summary>True to replace a pair the vault already holds (a rotation, ADR-063); without it a vault that holds
    /// <see cref="AgentSigningVaultKeys.PrivateKey"/> refuses with a 409.</summary>
    public bool ReplaceExisting { get; init; }
}

/// <summary>What the generation answers: the public half only. The private key is stored in the vault and is
/// never part of an answer; it is read only by the pipeline step that signs.</summary>
public sealed record AgentSigningKeyDto
{
    /// <summary>The entry to add to the <c>keys</c> array of <c>trusted-agent-release-keys.json</c>, on one line.</summary>
    public string PublicEntryJson { get; init; } = string.Empty;

    /// <summary>The identifier the signatures carry: the first 32 hexadecimal characters (lowercase) of the SHA-256 of the DER SubjectPublicKeyInfo.</summary>
    public string KeyId { get; init; } = string.Empty;

    /// <summary>True when a previous pair was replaced.</summary>
    public bool ReplacedExisting { get; init; }
}
