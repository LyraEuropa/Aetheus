// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Exceptions;

/// <summary>A 403 a business rule decides once the target is read (O-21 review: the Owner level, a member holding
/// rights the caller lacks). <see cref="Exception.Message"/> stays English (logs, audit, API clients); <see cref="Code"/>
/// names the refusal for the front to say in the user's language.</summary>
public sealed class ForbiddenException(string message, string code) : Exception(message)
{
    public string Code { get; } = code;
}
