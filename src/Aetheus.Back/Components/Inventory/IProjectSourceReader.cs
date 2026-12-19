// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Inventory;

public sealed record ProjectSourceFile(string Path, string BlobId);

/// <summary>The files of a revision, and its <paramref name="Links"/>: the entries that are no file of the tree (a submodule, mode
/// 160000, names another repository's commit; a symbolic link, mode 120000, another path), whose content the inventory never reads.</summary>
public sealed record ProjectSourceTree(string CommitSha, IReadOnlyList<ProjectSourceFile> Files, IReadOnlyList<ProjectSourceFile>? Links = null);

/// <summary>
/// Reads the files of a repository, internal or mirrored: the seam that lets the coverage decision run
/// over an in-memory tree.
/// </summary>
public interface IProjectSourceReader
{
    /// <summary>Every file of a revision. Null when the revision or its full listing cannot be read.</summary>
    Task<ProjectSourceTree?> ReadTreeAsync(int repositoryId, string revision, CancellationToken ct);

    Task<Stream?> OpenFileAsync(int repositoryId, string commitSha, string path, CancellationToken ct);
}
