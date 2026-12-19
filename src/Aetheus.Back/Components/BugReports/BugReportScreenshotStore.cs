// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.BugReports;

public sealed class BugReportScreenshotStore(IConfiguration configuration) : IBugReportScreenshotStore
{
    private const string Folder = "bug-reports";

    private readonly string _basePath = Path.GetFullPath(configuration.GetValue("ArtifactStorage:BasePath", "./data/artifacts")!);

    public async Task<string> SaveAsync(int projectId, ReadOnlyMemory<byte> png, CancellationToken ct = default)
    {
        var relativePath = Path.Combine(Folder, projectId.ToString(System.Globalization.CultureInfo.InvariantCulture), $"{Guid.NewGuid():N}.png");
        var fullPath = Resolve(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await using var file = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await file.WriteAsync(png, ct).ConfigureAwait(false);
        return relativePath;
    }

    public Stream? Open(string relativePath)
    {
        var fullPath = Resolve(relativePath);
        return File.Exists(fullPath)
            ? new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true)
            : null;
    }

    public void Delete(string relativePath)
    {
        var fullPath = Resolve(relativePath);
        if (File.Exists(fullPath))
            File.Delete(fullPath);
    }

    public void DeleteProject(int projectId)
    {
        var directory = Resolve(Path.Combine(Folder, projectId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

    /// <summary>The full path of a store-relative path, refused when it leaves the bug report folder (traversal).</summary>
    private string Resolve(string relativePath)
    {
        var folder = Path.GetFullPath(Path.Combine(_basePath, Folder)).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(Path.Combine(_basePath, relativePath));
        // Trailing separator on the root so a sibling prefix ("bug-reports-evil") cannot satisfy the guard.
        if (!fullPath.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(fullPath + Path.DirectorySeparatorChar, folder, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Path traversal detected");
        return fullPath;
    }
}
