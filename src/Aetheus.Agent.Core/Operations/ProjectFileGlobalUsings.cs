// SPDX-License-Identifier: EUPL-1.2
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Aetheus.Agent.Core.Operations;

/// <summary>
/// The global usings a project declares in MSBuild rather than in C#: the <c>&lt;Using&gt;</c> items of its
/// project file and of the nearest <c>Directory.Build.props</c> (namespace, <c>Static="true"</c> and
/// <c>Alias="X"</c> forms, <c>Remove</c> honoured). The build turns them into a generated
/// <c>GlobalUsings.g.cs</c> the analysis never reads, so a project that imports its entity namespace there left
/// <c>DbSet&lt;T&gt;</c> unresolved and its EF navigations counted as cycles (Themis, 2026-12-07). The files are
/// read as plain XML, never evaluated: an item whose value is an MSBuild expression is skipped and conditions are
/// not evaluated (an extra using only widens what a name can bind to).
/// <c>global using</c> directives written in C# need nothing here: the analysis compiles every source in one
/// compilation, where they already apply to every file.
/// The namespaces <c>ImplicitUsings</c> adds are left out on purpose: they are framework namespaces, which hold
/// no project type, so they cannot make a project type resolve; even an unresolved <c>ICollection&lt;Child&gt;</c>
/// keeps <c>Child</c> as its type argument and is recognised as a navigation. Merged into the one analysis
/// compilation, they could only make a project type name ambiguous with a framework one.
/// </summary>
internal static partial class ProjectFileGlobalUsings
{
    /// <summary>How far up from a project the nearest <c>Directory.Build.props</c> is looked for.</summary>
    private const int MaxPropsDepth = 12;

    /// <summary>
    /// One syntax tree holding, as <c>global using</c> directives, the MSBuild global usings of every project
    /// file given; null when there are none. Identical directives of several projects are written once, and an
    /// alias name already taken by another target keeps its first target (sorted by project path).
    /// </summary>
    public static SyntaxTree? Build(IEnumerable<string> projectFiles)
    {
        var directives = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var projectFile in projectFiles.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var item in Read(projectFile))
            {
                if (item.Alias is not null && !aliases.Add(item.Alias)) continue;
                var directive = item.Alias is not null ? $"global using {item.Alias} = global::{item.Name};"
                    : item.Static ? $"global using static global::{item.Name};"
                    : $"global using global::{item.Name};";
                if (seen.Add(directive)) directives.Add(directive);
            }
        }
        if (directives.Count == 0) return null;
        var text = new StringBuilder();
        foreach (var directive in directives) text.AppendLine(directive);
        return CSharpSyntaxTree.ParseText(text.ToString(), path: "AetheusProjectFileGlobalUsings.g.cs");
    }

    /// <summary>The global usings of one project, in evaluation order: the nearest Directory.Build.props, then
    /// the project file, each <c>Remove</c> dropping what came before it.</summary>
    private static List<UsingItem> Read(string projectFile)
    {
        var project = Load(projectFile);
        if (project is null) return [];
        var props = FindDirectoryBuildProps(Path.GetDirectoryName(Path.GetFullPath(projectFile)));
        var documents = props is null ? [project] : new[] { Load(props), project }.OfType<XDocument>().ToArray();

        var items = new List<UsingItem>();
        foreach (var element in documents.SelectMany(document => document.Descendants())
                     .Where(element => element.Name.LocalName == "Using" && element.Parent?.Name.LocalName == "ItemGroup"))
        {
            if (Values(element, "Remove") is { } removed)
            {
                items.RemoveAll(item => removed.Contains(item.Name, StringComparer.OrdinalIgnoreCase));
                continue;
            }
            var alias = Metadata(element, "Alias");
            if (alias is not null && !IdentifierPattern().IsMatch(alias)) continue;
            var isStatic = string.Equals(Metadata(element, "Static"), "true", StringComparison.OrdinalIgnoreCase);
            foreach (var name in Values(element, "Include") ?? [])
                items.Add(new UsingItem(name, isStatic, alias));
        }
        return items;
    }

    // The names of an Include or Remove attribute (semicolon-separated), keeping only plain dotted names: an
    // MSBuild expression cannot be evaluated here, and only a valid name may reach the generated source.
    private static string[]? Values(XElement element, string attribute) =>
        element.Attribute(attribute)?.Value
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(value => QualifiedNamePattern().IsMatch(value))
            .ToArray();

    // Item metadata can be written as an attribute or as a child element.
    private static string? Metadata(XElement element, string name) =>
        (element.Attribute(name)?.Value ?? element.Elements().FirstOrDefault(child => child.Name.LocalName == name)?.Value)?.Trim() is { Length: > 0 } value
            ? value
            : null;

    private static string? FindDirectoryBuildProps(string? directory)
    {
        for (var depth = 0; depth < MaxPropsDepth && directory is not null; depth++)
        {
            var candidate = Path.Combine(directory, "Directory.Build.props");
            if (File.Exists(candidate)) return candidate;
            directory = Path.GetDirectoryName(directory);
        }
        return null;
    }

    private static XDocument? Load(string path)
    {
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(path, settings);
            return XDocument.Load(reader);
        }
        catch (Exception exception) when (exception is XmlException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"^@?[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();

    [GeneratedRegex(@"^@?[A-Za-z_][A-Za-z0-9_]*(\.@?[A-Za-z_][A-Za-z0-9_]*)*$", RegexOptions.CultureInvariant)]
    private static partial Regex QualifiedNamePattern();

    private sealed record UsingItem(string Name, bool Static, string? Alias);
}
