// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics.CodeAnalysis;

namespace Aetheus.Shared.Components.Auth;

/// <summary>
/// Creation response. Carries the FULL plaintext <see cref="PlaintextToken"/> exactly once - the
/// database only ever stores an HMAC-SHA256 hash. The caller must surface it to the user immediately;
/// it can never be retrieved again.
/// </summary>
/// <remarks>Alone in its file on purpose: its SEC004 suppression is the one STD-NOSUPPRESS exception
/// recorded for this path in <c>.config/verify-rules.json</c>, so nothing else may live here.</remarks>
public sealed record CreatedPersonalAccessTokenDto
{
    public PersonalAccessTokenDto Token { get; init; } = new();

    /// <summary>Plaintext token, shown once. Prefixed <c>aeth_pat_</c>. Never logged, never persisted.</summary>
    [SuppressMessage("Aetheus.Security", "SEC004",
        Justification = "Issuance response. Returning the plaintext exactly once, to the caller that just minted it, is what this contract exists for; the database keeps only its HMAC-SHA256 hash and no other endpoint can ever read it back.")]
    public string PlaintextToken { get; init; } = string.Empty;
}
