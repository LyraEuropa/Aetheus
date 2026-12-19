// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Git;

public enum GitCommitLookupStatus
{
    /// <summary>Git ran and returned the commit.</summary>
    Found,

    /// <summary>Git ran and said the object does not exist in the repository.</summary>
    Absent,

    /// <summary>Git did not give an answer (timeout, missing repository directory, any other failure): nothing is known about the commit.</summary>
    Failed
}

/// <summary>The answer to "is this commit in the repository": a failed git command is never reported as an absent commit.</summary>
public sealed record GitCommitLookup(GitCommitLookupStatus Status, GitLightCommitDto? Commit, int ExitCode, string Error)
{
    public static GitCommitLookup Found(GitLightCommitDto commit) => new(GitCommitLookupStatus.Found, commit, 0, string.Empty);

    public static GitCommitLookup Absent(int exitCode, string error) => new(GitCommitLookupStatus.Absent, null, exitCode, error);

    public static GitCommitLookup Failed(int exitCode, string error) => new(GitCommitLookupStatus.Failed, null, exitCode, error);
}
