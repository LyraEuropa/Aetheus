// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Aetheus.Back.Components.Inventory;

/// <summary>
/// R14-2 fifth verification (decision 2026-12-14): whether every file an MSBuild file of the repository imports is a file of the repository
/// the inventory sees. An import of an absolute path, of a computed path, or of a path that leaves the repository brings what the inventory
/// cannot read, so its file is a gap of .NET (<see cref="InventoryGapCodes.MsBuildFileNotRead"/>).
/// </summary>
internal static partial class MsBuildImports
{
    private const string ThisFileDirectory = "$(MSBuildThisFileDirectory)";

    /// <summary>
    /// True when each <c>Import</c> of the file at <paramref name="path"/> is an SDK import (<c>Sdk=</c>) of a file of the SDK, or names a
    /// <c>.props</c> or <c>.targets</c> of the repository's tree (<paramref name="exists"/>): a relative literal path, from the file's folder
    /// or from <c>$(MSBuildThisFileDirectory)</c>, that stays in the repository, or the next <c>Directory.Build.props</c>/<c>.targets</c> up
    /// (<c>$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))</c>) when the repository holds one
    /// above the file (<paramref name="exists"/>). Anything else, an empty or unknown form included, is false.
    /// </summary>
    /// <remarks>
    /// R14-2 sixth verification: a <c>ProjectReference</c> follows the same rule (any file name), since the project it names is
    /// restored and built with its packages: an absolute, computed or outside path names a project the inventory cannot see.
    /// R14-2 eighth verification: so does the <c>Projects</c> of an <c>MSBuild</c> task, which restores or builds the projects it names; the
    /// imported file must be in the tree (a file generated at build time, or absent, is not read); an SDK import (<c>Sdk=</c>) must name a
    /// file of the SDK (a relative path that stays in it), never an absolute or outside one. An item or a task is evaluated from the folder
    /// of the project, not of the imported file: outside a project (or its user file), its relative path must stay in the repository from
    /// the repository's root, the shallowest folder a project can have.
    /// </remarks>
    public static bool StayInRepository(string path, string xml, Func<string, bool> exists)
    {
        var directory = DirectoryOf(path);
        var projectDirectory = IsProjectOrItsUserFile(path[(path.LastIndexOf('/') + 1)..]) ? directory : string.Empty;
        return SafeXml.Load(xml).Descendants().All(element => StaysInRepository(element, directory, projectDirectory, exists));
    }

    /// <summary>The rule of one element, its name and its attributes' names matched whatever their case (r14c, broader than MSBuild on purpose,
    /// see <see cref="MsBuildXml"/>).</summary>
    private static bool StaysInRepository(XElement element, string directory, string projectDirectory, Func<string, bool> exists)
    {
        if (MsBuildXml.Is(element, "Import"))
            return MsBuildXml.Attribute(element, "Sdk") is null
                ? IsRepositoryImport(directory, Value(element, "Project"), exists)
                : IsSdkFile(Value(element, "Project"));
        if (MsBuildXml.Is(element, "ProjectReference"))
            return MsBuildXml.Attribute(element, "Include") is null || FromProject(directory, projectDirectory, Value(element, "Include")) is not null;
        return !MsBuildXml.Is(element, "MSBuild") || FromProject(directory, projectDirectory, Value(element, "Projects")) is not null;
    }

    private static string Value(XElement element, string attribute) => MsBuildXml.Attribute(element, attribute)?.Value.Trim() ?? string.Empty;

    private static string DirectoryOf(string path) => path.Contains('/', StringComparison.Ordinal) ? path[..path.LastIndexOf('/')] : string.Empty;

    /// <summary>A project (<c>.csproj</c>, any <c>.*proj</c>) or the user file MSBuild imports beside it (<c>App.csproj.user</c>): its
    /// folder is the folder of the project.</summary>
    private static bool IsProjectOrItsUserFile(string name)
    {
        var stem = name.EndsWith(".user", StringComparison.OrdinalIgnoreCase) ? name[..^".user".Length] : name;
        return Path.GetExtension(stem).EndsWith("proj", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The repository path of an item or task path: from the file's folder after <c>$(MSBuildThisFileDirectory)</c>, else from
    /// the project's folder (<paramref name="projectDirectory"/>, the root when the project is not known).</summary>
    private static string? FromProject(string directory, string projectDirectory, string value) =>
        Inside(value.StartsWith(ThisFileDirectory, StringComparison.OrdinalIgnoreCase) ? directory : projectDirectory, value);

    private static bool IsRepositoryImport(string directory, string project, Func<string, bool> exists)
    {
        if (NextBuildFileAbove().Match(project) is { Success: true } above)
            return HasAbove(directory, above.Groups["file"].Value, exists);
        return Inside(directory, project) is { } resolved
               && (resolved.EndsWith(".props", StringComparison.OrdinalIgnoreCase) || resolved.EndsWith(".targets", StringComparison.OrdinalIgnoreCase))
               && resolved.IndexOfAny(['*', '?']) < 0
               && exists(resolved);
    }

    /// <summary>Whether the <c>Project</c> of an SDK import names a file of the SDK: a literal relative path that never goes up.</summary>
    private static bool IsSdkFile(string project) =>
        project.Length > 0
        && project.IndexOfAny(['$', '@', '%', ';', ':', '*', '?']) < 0
        && project[0] is not ('/' or '\\')
        && !project.Replace('\\', '/').Split('/').Contains("..", StringComparer.Ordinal);

    /// <summary>The repository path a literal relative path (or one from <c>$(MSBuildThisFileDirectory)</c>) names; null when it is empty,
    /// absolute, computed, a list, or leaves the repository.</summary>
    internal static string? Inside(string directory, string value)
    {
        var relative = value.StartsWith(ThisFileDirectory, StringComparison.OrdinalIgnoreCase) ? value[ThisFileDirectory.Length..] : value;
        if (relative.Length == 0 || relative.IndexOfAny(['$', '@', '%', ';', ':']) >= 0 || relative[0] is '/' or '\\') return null;
        return Resolve(directory, relative);
    }

    /// <summary>The repository path of <paramref name="relative"/> from <paramref name="directory"/>; null when it leaves the repository.</summary>
    private static string? Resolve(string directory, string relative)
    {
        var parts = directory.Length == 0 ? [] : directory.Split('/').ToList();
        foreach (var segment in relative.Replace('\\', '/').Split('/'))
        {
            if (segment is "" or ".") continue;
            if (segment != "..") parts.Add(segment);
            else if (parts.Count == 0) return null;
            else parts.RemoveAt(parts.Count - 1);
        }

        return string.Join('/', parts);
    }

    /// <summary>Whether a folder above <paramref name="directory"/>, in the repository, holds <paramref name="file"/>: MSBuild then stops
    /// there, else it goes on above the repository.</summary>
    private static bool HasAbove(string directory, string file, Func<string, bool> exists)
    {
        var current = directory;
        while (current.Length > 0)
        {
            current = current.Contains('/', StringComparison.Ordinal) ? current[..current.LastIndexOf('/')] : string.Empty;
            if (exists(current.Length == 0 ? file : current + "/" + file)) return true;
        }

        return false;
    }

    [GeneratedRegex(@"^\$\(\[MSBuild\]::GetPathOfFileAbove\(\s*'(?<file>Directory\.Build\.(props|targets))'\s*,\s*'\$\(MSBuildThisFileDirectory\)\.\./?'\s*\)\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NextBuildFileAbove();
}
