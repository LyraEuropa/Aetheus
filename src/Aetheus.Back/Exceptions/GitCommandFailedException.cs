// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Exceptions;

/// <summary>A git command did not run to an answer (a timeout, a missing repository directory, a non-zero exit that does
/// not say "no such object"), so the question it was asked is unanswered. It is not a "not found": the middleware answers
/// a server error and logs the exit code and the error output.</summary>
public sealed class GitCommandFailedException(string operation, int exitCode, string error)
    : Exception($"git {operation} failed with exit code {exitCode}: {error}")
{
    public string Operation { get; } = operation;
    public int ExitCode { get; } = exitCode;
    public string Error { get; } = error;
}
