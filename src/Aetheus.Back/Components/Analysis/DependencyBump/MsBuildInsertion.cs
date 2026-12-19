// SPDX-License-Identifier: EUPL-1.2
using System.Xml;
using System.Xml.Linq;

namespace Aetheus.Back.Components.Analysis.DependencyBump;

/// <summary>
/// O-23: adds one package item or one property to an MSBuild file by inserting whole lines of text, so everything else stays as written
/// (comments, indentation, attribute order, line endings). Only the characters a package id or a version may hold are ever written, so
/// nothing inserted can close an attribute or an element. The result is parsed again and must hold exactly one more element (two when a
/// group had to be opened) with what was asked for; otherwise nothing is returned.
/// </summary>
internal static class MsBuildInsertion
{
    /// <summary>The text with <c>&lt;{item} Include="{name}" Version="{version}" /&gt;</c> added in the unconditioned item group that holds its
    /// alphabetical neighbour among the <paramref name="item"/> elements, at its sorted place there, or in a new item group before
    /// <c>&lt;/Project&gt;</c> when no group holds one. Null, with the reason, when the file is not an MSBuild project, already holds
    /// the item, or is laid out so that a line cannot be inserted cleanly.</summary>
    public static string? AddItem(string text, string item, string name, string version, out string? error)
    {
        if (Open(text, [item, name, version], out var bom, out var body, out error) is not { } root) return null;
        var lineStarts = MsBuildDocument.LineStarts(body);
        var comparer = StringComparer.OrdinalIgnoreCase;
        var items = root.Elements()
            .Where(group => group.Name.LocalName == "ItemGroup" && group.Attribute("Condition") is null)
            .SelectMany(group => group.Elements()
                .Where(element => element.Name.LocalName == item && element.Attribute("Include") is not null)
                .Select(element => (Group: group, Element: element, Include: element.Attribute("Include")!.Value)))
            .ToList();
        if (root.Descendants().Any(element => element.Name.LocalName == item && comparer.Equals(element.Attribute("Include")?.Value, name)))
        {
            error = $"The file already holds a {item} for {name}.";
            return null;
        }

        var line = $"<{item} Include=\"{name}\" Version=\"{version}\" />";
        string? insertion;
        int at;
        if (items.Count == 0)
        {
            var unit = IndentOf(body, lineStarts, root.Elements().FirstOrDefault()) ?? "  ";
            var newLine = NewLine(body);
            at = ClosingLine(body, lineStarts, root, root.LastNode as XElement);
            insertion = $"{unit}<ItemGroup>{newLine}{unit}{unit}{line}{newLine}{unit}</ItemGroup>{newLine}";
        }
        else
        {
            var neighbour = items.Where(entry => comparer.Compare(entry.Include, name) < 0).OrderBy(entry => entry.Include, comparer).LastOrDefault();
            var group = neighbour.Group ?? items[0].Group;
            var inGroup = items.Where(entry => entry.Group == group).ToList();
            var next = inGroup.Find(entry => comparer.Compare(entry.Include, name) > 0);
            var anchor = next.Element ?? inGroup[^1].Element;
            var indent = IndentOf(body, lineStarts, anchor);
            at = next.Element is not null ? LineStartOf(body, lineStarts, next.Element) : ClosingLine(body, lineStarts, group, anchor);
            insertion = indent is null ? null : indent + line + NewLine(body);
        }

        if (insertion is null || at < 0)
        {
            error = "The file is not laid out one element per line where the item would go: it is not edited by hand here.";
            return null;
        }

        var result = body.Insert(at, insertion);
        error = VerifyItem(body, result, item, name, version);
        return error is null ? bom + result : null;
    }

    /// <summary>The text with <c>&lt;{property}&gt;{value}&lt;/{property}&gt;</c> added at the end of the unconditioned property group that holds
    /// <paramref name="besideProperty"/>, else the first unconditioned one, else in a new group before <c>&lt;/Project&gt;</c>.
    /// Null, with the reason, when the file is not an MSBuild project or is laid out so that a line cannot be inserted cleanly.</summary>
    public static string? AddProperty(string text, string property, string value, string? besideProperty, out string? error)
    {
        if (Open(text, [property, value], out var bom, out var body, out error) is not { } root) return null;
        var lineStarts = MsBuildDocument.LineStarts(body);
        var groups = root.Elements().Where(group => group.Name.LocalName == "PropertyGroup" && group.Attribute("Condition") is null).ToList();
        var group = groups.Find(candidate => candidate.Elements().Any(child => child.Name.LocalName == besideProperty)) ?? groups.FirstOrDefault();
        var line = $"<{property}>{value}</{property}>";
        var newLine = NewLine(body);
        string? insertion;
        int at;
        if (group?.Elements().LastOrDefault() is { } last)
        {
            at = ClosingLine(body, lineStarts, group, last);
            insertion = IndentOf(body, lineStarts, last) is { } indent ? indent + line + newLine : null;
        }
        else if (group is null)
        {
            var unit = IndentOf(body, lineStarts, root.Elements().FirstOrDefault()) ?? "  ";
            at = ClosingLine(body, lineStarts, root, root.LastNode as XElement);
            insertion = $"{unit}<PropertyGroup>{newLine}{unit}{unit}{line}{newLine}{unit}</PropertyGroup>{newLine}";
        }
        else
        {
            at = -1;
            insertion = null;
        }

        if (insertion is null || at < 0)
        {
            error = "The file is not laid out one element per line where the property would go: it is not edited by hand here.";
            return null;
        }

        var result = body.Insert(at, insertion);
        error = VerifyProperty(body, result, property, value);
        return error is null ? bom + result : null;
    }

    /// <summary>The root <c>Project</c> element of the text without its byte order mark, or null with the reason. Every value to write is checked
    /// first: a package id, a version, an element name or <c>true</c> holds nothing else than letters, digits and <c>. - + _</c>.</summary>
    private static XElement? Open(string text, IEnumerable<string> written, out string bom, out string body, out string? error)
    {
        bom = text.StartsWith('\uFEFF') ? "\uFEFF" : string.Empty;
        body = text[bom.Length..];
        error = null;
        if (written.Any(value => value.Length == 0 || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+' or '_')))
        {
            error = "A name or a version holds characters that are not written into an MSBuild file.";
            return null;
        }

        XDocument document;
        try
        {
            document = MsBuildDocument.Load(body, withLineInfo: true);
        }
        catch (XmlException)
        {
            error = "The file is not an XML document.";
            return null;
        }

        if (document.Root is { Name.LocalName: "Project" } root) return root;
        error = "The file is not an MSBuild project.";
        return null;
    }

    private static string NewLine(string body) => body.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    /// <summary>The offset of the <c>&lt;</c> that opens <paramref name="element"/>, or -1.</summary>
    private static int OpeningOf(string body, List<int> lineStarts, XElement element)
    {
        if (element is not IXmlLineInfo info || !info.HasLineInfo()) return -1;
        var nameStart = MsBuildDocument.OffsetOf(lineStarts, info.LineNumber, info.LinePosition);
        return nameStart >= 1 && nameStart <= body.Length && body[nameStart - 1] == '<' ? nameStart - 1 : -1;
    }

    /// <summary>The start of the line of <paramref name="offset"/> when only spaces or tabs precede it on that line, else -1.</summary>
    private static int LineStartBefore(string body, List<int> lineStarts, int offset)
    {
        if (offset < 0) return -1;
        var index = lineStarts.BinarySearch(offset);
        var start = lineStarts[index >= 0 ? index : ~index - 1];
        return body.AsSpan(start, offset - start).IndexOfAnyExcept(' ', '\t') < 0 ? start : -1;
    }

    private static int LineStartOf(string body, List<int> lineStarts, XElement element) =>
        LineStartBefore(body, lineStarts, OpeningOf(body, lineStarts, element));

    /// <summary>The spaces or tabs before <paramref name="element"/> on its line, or null when something else precedes it there.</summary>
    private static string? IndentOf(string body, List<int> lineStarts, XElement? element)
    {
        if (element is null) return null;
        var opening = OpeningOf(body, lineStarts, element);
        var start = LineStartBefore(body, lineStarts, opening);
        return start < 0 ? null : body[start..opening];
    }

    /// <summary>The start of the line of the closing tag of <paramref name="container"/>, searched after <paramref name="lastChild"/> (or the
    /// container's own opening tag), or -1 when it is not alone at the start of its line.</summary>
    private static int ClosingLine(string body, List<int> lineStarts, XElement container, XElement? lastChild)
    {
        var from = OpeningOf(body, lineStarts, lastChild ?? container);
        if (from < 0) return -1;
        var closing = container == container.Document?.Root
            ? body.LastIndexOf("</" + container.Name.LocalName, StringComparison.Ordinal)
            : body.IndexOf("</" + container.Name.LocalName, from, StringComparison.Ordinal);
        return closing < from ? -1 : LineStartBefore(body, lineStarts, closing);
    }

    private static string? VerifyItem(string original, string edited, string item, string name, string version)
    {
        try
        {
            var before = MsBuildDocument.Load(original, withLineInfo: false);
            var after = MsBuildDocument.Load(edited, withLineInfo: false);
            var added = after.Descendants().Where(element => element.Name.LocalName == item
                                                             && string.Equals(element.Attribute("Include")?.Value, name, StringComparison.OrdinalIgnoreCase)).ToList();
            var grown = after.Descendants().Count() - before.Descendants().Count();
            return added.Count == 1 && added[0].Attribute("Version")?.Value == version && added[0].Parent?.Attribute("Condition") is null
                   && grown is 1 or 2 && after.Root?.Name == before.Root?.Name
                ? null
                : "The edited file does not hold the one item that was added, or differs by more than it.";
        }
        catch (XmlException)
        {
            return "The edited file does not parse.";
        }
    }

    private static string? VerifyProperty(string original, string edited, string property, string value)
    {
        try
        {
            var before = MsBuildDocument.Load(original, withLineInfo: false);
            var after = MsBuildDocument.Load(edited, withLineInfo: false);
            var added = after.Descendants().Where(element => element.Name.LocalName == property).ToList();
            var grown = after.Descendants().Count() - before.Descendants().Count();
            return added.Count == 1 && added[0].Value == value && added[0].Parent is { Name.LocalName: "PropertyGroup" } group
                   && group.Attribute("Condition") is null && grown is 1 or 2
                ? null
                : "The edited file does not hold the one property that was added, or differs by more than it.";
        }
        catch (XmlException)
        {
            return "The edited file does not parse.";
        }
    }
}
