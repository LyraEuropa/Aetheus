// SPDX-License-Identifier: EUPL-1.2
using System.Xml;
using System.Xml.Linq;

namespace Aetheus.Agent.Core.Operations;

/// <param name="ProjectFile">The full path of the .csproj the source belongs to, null when it was inferred
/// from the folders.</param>
internal sealed record ArchitectureProjectIdentity(string Project, string Assembly, string? ProjectFile);

/// <summary>
/// Which project, and which assembly, a source file belongs to, and which projects each project can see.
/// The architecture analysis binds every source in one compilation, so a name a project cannot see in its
/// own build (a property declared by <c>@inject</c> in a .razor file, which the analysis does not read) can
/// bind to a type of the same name in another project. Once the repository declares its project graph (at
/// least one analyzed project file lists a <c>ProjectReference</c>), a reference from a project to a type of a
/// project outside its references is that kind of binding, not a dependency the build can have (R-21).
/// </summary>
internal sealed class ArchitectureProjectResolver
{
    private readonly Dictionary<string, ArchitectureProjectIdentity> byDirectory = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ProjectFile> projectFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> closures = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True once an analyzed project file lists a <c>ProjectReference</c>: the graph is known.</summary>
    private bool declaresProjectGraph;

    /// <summary>Resolves the project of every source first, so the project graph is known before any edge.</summary>
    public void Prepare(IEnumerable<string> paths)
    {
        foreach (var path in paths) Resolve(path, null);
        declaresProjectGraph = projectFiles.Values.Any(project => project.References.Count > 0);
    }

    /// <summary>The full paths of the project files read so far, the ones of every prepared source included.</summary>
    public IReadOnlyCollection<string> ProjectFiles => projectFiles.Keys;

    public ArchitectureProjectIdentity Resolve(string? path, string? assemblyName)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            var fallback = assemblyName ?? string.Empty;
            return new ArchitectureProjectIdentity(fallback, fallback, null);
        }
        var directory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? string.Empty;
        if (byDirectory.TryGetValue(directory, out var cached)) return cached;
        var projectFile = FindProjectFile(path);
        return byDirectory[directory] = projectFile is not null
            ? Read(projectFile).Identity
            : InferIdentity(path, assemblyName);
    }

    /// <summary>Whether <paramref name="source"/> can reference a type of <paramref name="target"/> in its own
    /// build: itself, or a project it references, directly or through another one. Without a declared project
    /// graph, or for a project inferred from the folders, nothing says otherwise.</summary>
    public bool CanSee(ArchitectureProjectIdentity source, ArchitectureProjectIdentity target)
    {
        if (string.Equals(source.Project, target.Project, StringComparison.Ordinal)) return true;
        if (!declaresProjectGraph || source.ProjectFile is null || target.ProjectFile is null) return true;
        return Closure(source.ProjectFile).Contains(target.ProjectFile);
    }

    private HashSet<string> Closure(string projectFile)
    {
        if (closures.TryGetValue(projectFile, out var cached)) return cached;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { projectFile };
        var pending = new Stack<string>([projectFile]);
        while (pending.Count > 0)
            foreach (var reference in Read(pending.Pop()).References)
                if (File.Exists(reference) && seen.Add(reference)) pending.Push(reference);
        return closures[projectFile] = seen;
    }

    // The project named by its .csproj, the assembly it builds (its AssemblyName when set) and the project
    // files it references. A reference whose path is an MSBuild property cannot be resolved here and points
    // outside the analyzed sources anyway (a local clone of a package).
    private ProjectFile Read(string projectFile)
    {
        var fullPath = Path.GetFullPath(projectFile);
        if (projectFiles.TryGetValue(fullPath, out var cached)) return cached;
        var project = Path.GetFileNameWithoutExtension(fullPath);
        var document = Load(fullPath);
        var assembly = document?.Descendants("AssemblyName")
            .Select(element => element.Value.Trim())
            .FirstOrDefault(value => value.Length > 0) ?? project;
        var directory = Path.GetDirectoryName(fullPath) ?? string.Empty;
        var references = document?.Descendants("ProjectReference")
            .Select(element => element.Attribute("Include")?.Value.Trim())
            .Where(include => !string.IsNullOrEmpty(include) && !include.Contains("$(", StringComparison.Ordinal))
            .Select(include => Path.GetFullPath(Path.Combine(directory, include!.Replace('\\', Path.DirectorySeparatorChar))))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];
        return projectFiles[fullPath] = new ProjectFile(
            new ArchitectureProjectIdentity(project, assembly, fullPath), references);
    }

    private static XDocument? Load(string projectFile)
    {
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(projectFile, settings);
            return XDocument.Load(reader);
        }
        catch (Exception exception) when (exception is XmlException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // No project file: the folder under src/ or tests/, else the file's own folder.
    private static ArchitectureProjectIdentity InferIdentity(string path, string? assemblyName)
    {
        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < segments.Length - 1; index++)
        {
            if (segments[index] is "src" or "tests")
                return new ArchitectureProjectIdentity(segments[index + 1], segments[index + 1], null);
        }
        var name = segments.Length > 1 ? segments[^2] : assemblyName ?? string.Empty;
        return new ArchitectureProjectIdentity(name, name, null);
    }

    private static string? FindProjectFile(string sourcePath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(sourcePath));
        for (var depth = 0; depth < 12 && directory is not null; depth++)
        {
            string? project = null;
            try
            {
                if (Directory.Exists(directory))
                    project = Directory.EnumerateFiles(directory, "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
            if (project is not null) return project;
            if (File.Exists(Path.Combine(directory, "Aetheus.slnx"))) return null;
            directory = Path.GetDirectoryName(directory);
        }
        return null;
    }

    private sealed record ProjectFile(ArchitectureProjectIdentity Identity, IReadOnlyList<string> References);
}
