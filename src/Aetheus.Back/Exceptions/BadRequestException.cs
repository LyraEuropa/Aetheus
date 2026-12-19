// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Exceptions;

/// <summary>A 400. <see cref="Exception.Message"/> stays English (logs, audit, API clients);
/// <see cref="Problems"/>, when given, carries the same refusal as codes the front translates, and
/// <see cref="Code"/>, when given, names the refusal for the front to say in the user's language.</summary>
public sealed class BadRequestException(string message, IReadOnlyList<ProblemDto>? problems = null, string? code = null) : Exception(message)
{
    public IReadOnlyList<ProblemDto>? Problems { get; } = problems is { Count: > 0 } ? problems : null;

    public string? Code { get; } = code;
}
