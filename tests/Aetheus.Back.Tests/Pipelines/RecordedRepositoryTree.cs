// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Git;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// A branch of a mid-size repository replayed to the setup probe: the paths of its tree in the form <c>git ls-tree -r --name-only</c> prints
/// them (<c>tests/fixtures/meridian-develop/tree.txt</c>, a fictitious Meridian repository laid out like a mid-size .NET solution, on its <c>develop</c> branch: 121 directories, 1017
/// files) and the content of the few files the probe reads (<c>blobs/</c>, a path written with <c>~</c> for <c>/</c> and suffixed <c>.blob</c>, so no recorded <c>.csproj</c> is taken
/// for a project of this repository by its delivery checks). A file
/// without recorded content reads as binary (not readable), like an unreadable file would. Listings are counted so a test can
/// say how many the probe made.
/// </summary>
internal sealed class RecordedRepositoryTree
{
    public const int RepositoryId = 4;

    private readonly Dictionary<string, List<GitLightTreeEntryDto>> _directories = new(StringComparer.Ordinal);
    private const string BlobSuffix = ".blob";

    private readonly Dictionary<string, string> _blobs;

    private RecordedRepositoryTree(IEnumerable<string> paths, Dictionary<string, string> blobs)
    {
        _blobs = blobs;
        _directories[string.Empty] = [];
        foreach (var path in paths)
        {
            var parent = string.Empty;
            foreach (var segment in path.Split('/'))
            {
                var full = parent.Length == 0 ? segment : $"{parent}/{segment}";
                var isFile = full == path;
                var siblings = _directories[parent];
                if (!siblings.Exists(entry => entry.Path == full))
                    siblings.Add(new GitLightTreeEntryDto
                    {
                        Name = segment,
                        Path = full,
                        Type = isFile ? GitTreeEntryType.Blob : GitTreeEntryType.Tree
                    });
                if (!isFile && !_directories.ContainsKey(full)) _directories[full] = [];
                parent = full;
            }
        }
    }

    public int DirectoryCount => _directories.Count - 1;

    public int Listings { get; private set; }

    /// <summary>A tree written by a test: the paths of its files, and the content of the ones the probe may read.</summary>
    public static RecordedRepositoryTree FromPaths(IEnumerable<string> paths, Dictionary<string, string> blobs) => new(paths, blobs);

    public static RecordedRepositoryTree Load(string name)
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "fixtures", name);
        var paths = File.ReadAllLines(Path.Combine(folder, "tree.txt")).Where(line => line.Length > 0);
        var blobs = Directory.GetFiles(Path.Combine(folder, "blobs"))
            .Where(file => file.EndsWith(BlobSuffix, StringComparison.Ordinal))
            .ToDictionary(file => Path.GetFileName(file)[..^BlobSuffix.Length].Replace('~', '/'), File.ReadAllText, StringComparer.Ordinal);
        return new RecordedRepositoryTree(paths, blobs);
    }

    public IGitLightService Service()
    {
        var git = Substitute.For<IGitLightService>();
        git.GetTreeAsync(RepositoryId, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                Listings++;
                return Task.FromResult(_directories[call.ArgAt<string?>(2) ?? string.Empty]);
            });
        git.GetBlobAsync(RepositoryId, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var path = call.ArgAt<string>(2);
                return Task.FromResult<GitLightBlobDto?>(_blobs.TryGetValue(path, out var content)
                    ? new GitLightBlobDto { Path = path, Content = content, Size = content.Length }
                    : new GitLightBlobDto { Path = path, IsBinary = true });
            });
        return git;
    }
}
