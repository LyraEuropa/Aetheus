// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;

namespace Aetheus.Agent.Core.Operations;

/// <summary>
/// The dependency graphs of a Godot project's GDScript, the counterpart of the C# type, namespace and project
/// graphs of <see cref="ArchitectureAnalyzer"/>. A script depends on another when it names it: a
/// <c>preload("res://…gd")</c> or <c>load("res://…gd")</c>, an <c>extends "res://…gd"</c>, or the global
/// <c>class_name</c> the other script declares, written as an identifier of its code (strings and comments are
/// not code). Three graphs are built from those references: <c>script</c> (one node per file, the type graph),
/// <c>folder</c> (the directory of each file, the namespace graph) and <c>module</c> (the first directory under
/// <c>res://</c>, the project graph, whose cycles are the headline <c>architecture.cycles</c>). Every group of
/// cycles of every graph is a finding, as in C# (ADR-056). A reference to a scene or a resource
/// (<c>.tscn</c>, <c>.tres</c>) is not a script dependency and is not read.
/// </summary>
public static partial class GdscriptArchitectureAnalyzer
{
    public const string ScriptGraph = "script";
    public const string FolderGraph = "folder";
    public const string ModuleGraph = "module";

    [GeneratedRegex(@"\b(?:preload|load)\s*\(\s*[""']res://([^""']+\.gd)[""']\s*\)", RegexOptions.CultureInvariant)]
    private static partial Regex LoadPattern();

    [GeneratedRegex(@"^\s*extends\s+[""']res://([^""']+\.gd)[""']", RegexOptions.CultureInvariant)]
    private static partial Regex ExtendsPathPattern();

    [GeneratedRegex(@"^\s*(?:@[A-Za-z_]\w*\s+)*class_name\s+([A-Za-z_]\w*)", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex ClassNamePattern();

    [GeneratedRegex(@"[A-Za-z_]\w*", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();

    /// <param name="files">Each script with its path relative to the project root (the folder holding
    /// <c>project.godot</c>), written with forward slashes, as <c>res://</c> names it.</param>
    public static ArchitectureReport Analyze(IReadOnlyList<(string RelativePath, string Content)> files)
    {
        var known = files.Select(file => file.RelativePath).ToHashSet(StringComparer.Ordinal);
        var classes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (path, content) in files)
        {
            var declaration = ClassNamePattern().Match(content);
            // Two scripts declaring one global class is an engine error; the first one keeps the name.
            if (declaration.Success) classes.TryAdd(declaration.Groups[1].Value, path);
        }
        var counts = new Dictionary<string, Dictionary<(string Source, string Target), int>>(StringComparer.Ordinal)
        {
            [ScriptGraph] = [],
            [FolderGraph] = [],
            [ModuleGraph] = []
        };
        foreach (var (path, content) in files)
            foreach (var target in References(content, classes))
                if (known.Contains(target) && !string.Equals(target, path, StringComparison.Ordinal))
                    AddEdges(counts, path, target);

        var graphs = counts.ToDictionary(
            item => item.Key, item => ArchitectureAnalyzer.BuildGraph(item.Value), StringComparer.Ordinal);
        var violations = new List<ArchitectureViolation>();
        foreach (var graph in graphs)
            for (var index = 0; index < graph.Value.Cycles.Count; index++)
                violations.Add(ArchitectureAnalyzer.CycleViolation(
                    graph.Key, graph.Value.Cycles[index], graph.Value.CycleGroups[index],
                    identifiedByGroup: graph.Key is ScriptGraph or FolderGraph));
        var folders = graphs[FolderGraph];
        return new ArchitectureReport(folders.Edges, folders.Cycles, violations, folders.Instability, graphs);
    }

    private static IEnumerable<string> References(string content, IReadOnlyDictionary<string, string> classes)
    {
        foreach (var raw in content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (raw.TrimStart().StartsWith('#')) continue;
            foreach (Match load in LoadPattern().Matches(raw)) yield return load.Groups[1].Value;
            var extends = ExtendsPathPattern().Match(raw);
            if (extends.Success) yield return extends.Groups[1].Value;
        }
        foreach (var line in IndentedSourceComplexityAnalyzer.ReadLogicalLines(content))
        {
            // The declaration of the script's own class names itself, not a dependency.
            if (line.Code.StartsWith("class_name", StringComparison.Ordinal)) continue;
            foreach (Match identifier in IdentifierPattern().Matches(line.Code))
                if (classes.TryGetValue(identifier.Value, out var target)) yield return target;
        }
    }

    private static void AddEdges(
        Dictionary<string, Dictionary<(string Source, string Target), int>> counts, string source, string target)
    {
        Add(counts[ScriptGraph], source, target);
        Add(counts[FolderGraph], Folder(source), Folder(target));
        Add(counts[ModuleGraph], Module(source), Module(target));
    }

    private static void Add(Dictionary<(string Source, string Target), int> edges, string source, string target)
    {
        if (string.Equals(source, target, StringComparison.Ordinal)) return;
        edges[(source, target)] = edges.GetValueOrDefault((source, target)) + 1;
    }

    /// <summary>The directory of a script, <c>.</c> for the project root.</summary>
    internal static string Folder(string relativePath)
    {
        var slash = relativePath.LastIndexOf('/');
        return slash < 0 ? "." : relativePath[..slash];
    }

    /// <summary>The first directory under the project root, <c>.</c> for a script at the root.</summary>
    internal static string Module(string relativePath)
    {
        var slash = relativePath.IndexOf('/', StringComparison.Ordinal);
        return slash < 0 ? "." : relativePath[..slash];
    }
}
