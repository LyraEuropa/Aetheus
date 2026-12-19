// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Aetheus.Back.Components.Inventory;

/// <summary>
/// R14-2 seventh verification: whether every project a solution builds is a file of the repository. A solution (<c>.sln</c>, <c>.slnx</c>,
/// <c>.slnf</c>) that names a project by an absolute, computed or outside path builds what the inventory cannot see: a gap of .NET.
/// </summary>
internal static partial class SolutionFiles
{
    public static bool IsSolution(string name) =>
        name.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when every project path of the solution at <paramref name="path"/> stays in the repository (see
    /// <see cref="MsBuildImports.Inside"/>); a solution that cannot be read that way is not.</summary>
    public static bool StayInRepository(string path, string content)
    {
        var directory = DirectoryOf(path);
        if (path.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase)) return FilterStaysInRepository(directory, content);
        var paths = path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
            ? XmlPaths(content)
            : SlnProject().Matches(content).Select(match => match.Groups["path"].Value);
        return paths.All(project => MsBuildImports.Inside(directory, project.Trim()) is not null);
    }

    private static string DirectoryOf(string path) => path.Contains('/', StringComparison.Ordinal) ? path[..path.LastIndexOf('/')] : string.Empty;

    /// <summary>A <c>.slnf</c> names its solution from its own folder, and the projects from the solution's folder.</summary>
    private static bool FilterStaysInRepository(string directory, string content)
    {
        var (solution, projects) = FilterPaths(content);
        return MsBuildImports.Inside(directory, solution.Trim()) is { } resolved
               && projects.All(project => MsBuildImports.Inside(DirectoryOf(resolved), project.Trim()) is not null);
    }

    /// <summary>Every <c>Path</c> attribute of a <c>.slnx</c> (projects, folders' files).</summary>
    private static IEnumerable<string> XmlPaths(string content) =>
        [.. SafeXml.Load(content).Descendants().Select(element => element.Attribute("Path")?.Value).OfType<string>()];

    /// <summary>The solution and the projects a <c>.slnf</c> filters; a shape other than the documented one reads as an empty path, which is
    /// not inside.</summary>
    private static (string Solution, List<string> Projects) FilterPaths(string content)
    {
        using var document = JsonDocument.Parse(content, ManifestJson.Options);
        if (!document.RootElement.TryGetProperty("solution", out var solution) || solution.ValueKind != JsonValueKind.Object) return (string.Empty, []);
        var projects = solution.TryGetProperty("projects", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(project => project.ValueKind == JsonValueKind.String ? project.GetString() ?? string.Empty : string.Empty).ToList()
            : [];
        return (ManifestJson.Text(solution, "path") ?? string.Empty, projects);
    }

    /// <summary>A project line of a <c>.sln</c>: <c>Project("{type}") = "Name", "relative\path.csproj", "{guid}"</c>.</summary>
    [GeneratedRegex(@"Project\(""[^""]*""\)\s*=\s*""[^""]*""\s*,\s*""(?<path>[^""]*)""", RegexOptions.CultureInvariant)]
    private static partial Regex SlnProject();
}
