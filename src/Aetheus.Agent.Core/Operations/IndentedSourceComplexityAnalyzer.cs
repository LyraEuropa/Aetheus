// SPDX-License-Identifier: EUPL-1.2
using System.Text;
using System.Text.RegularExpressions;

namespace Aetheus.Agent.Core.Operations;

/// <summary>The indentation-structured languages the platform measures without a compiler: GDScript (Godot) and
/// Python.</summary>
public enum IndentedLanguage
{
    GdScript,
    Python
}

/// <summary>One logical line of an indentation-structured source: the physical lines a bracket, a backslash or a
/// triple-quoted string joins, with every string literal reduced to <c>""</c> and every comment removed, so a
/// keyword written in a string or a comment is never counted.</summary>
public sealed record IndentedLogicalLine(int Line, int Indent, string Code);

/// <summary>
/// Cyclomatic complexity of GDScript and Python functions read from their source, with no interpreter and no
/// engine (the step runs on any agent, and the platform never runs Python on a Windows host). The structure is the
/// indentation; a function is a <c>func name</c> (GDScript, <c>static</c> and annotations included) or a
/// <c>def name</c> (Python, <c>async</c> included), and owns the lines indented under it. Its complexity is 1 plus
/// its decision points, the ones <see cref="ComplexityAnalyzer"/> counts in C#: <c>if</c> and <c>elif</c> (the
/// conditional expression included), <c>for</c>, <c>while</c>, each arm of a <c>match</c> (GDScript) or each
/// <c>case</c> (Python), each <c>except</c> (Python), and the short-circuit <c>and</c>, <c>or</c>, <c>&amp;&amp;</c>,
/// <c>||</c>. A nested named function (Python) is a unit of its own, as a C# local function is; an anonymous
/// GDScript lambda (<c>func(...)</c>) and a Python <c>lambda</c> stay in the function that writes them. Code outside
/// any function (a script's top level, a class body) is counted in the lines of code but belongs to no function,
/// as C# top-level statements do not.
/// </summary>
public static partial class IndentedSourceComplexityAnalyzer
{
    [GeneratedRegex(@"^(?:@[A-Za-z_]\w*(?:\([^)]*\))?\s+)*(?:static\s+)?func\s+([A-Za-z_]\w*)", RegexOptions.CultureInvariant)]
    private static partial Regex GdscriptFunctionPattern();

    [GeneratedRegex(@"^(?:async\s+)?def\s+([A-Za-z_]\w*)", RegexOptions.CultureInvariant)]
    private static partial Regex PythonFunctionPattern();

    [GeneratedRegex(@"^class\s+([A-Za-z_]\w*)", RegexOptions.CultureInvariant)]
    private static partial Regex ClassPattern();

    [GeneratedRegex(@"\b(?:if|elif|for|while|and|or)\b|&&|\|\|", RegexOptions.CultureInvariant)]
    private static partial Regex GdscriptDecisionPattern();

    [GeneratedRegex(@"\b(?:if|elif|for|while|and|or|except)\b", RegexOptions.CultureInvariant)]
    private static partial Regex PythonDecisionPattern();

    [GeneratedRegex(@"^match\b.*:$", RegexOptions.CultureInvariant)]
    private static partial Regex MatchPattern();

    [GeneratedRegex(@"^case\s+(?!=).*:$", RegexOptions.CultureInvariant)]
    private static partial Regex PythonCasePattern();

    /// <summary>The file extension of each language's sources.</summary>
    public static string Extension(IndentedLanguage language) => language == IndentedLanguage.GdScript ? ".gd" : ".py";

    /// <summary>The name a published metric carries for the language.</summary>
    public static string LanguageName(IndentedLanguage language) => language == IndentedLanguage.GdScript ? "gdscript" : "python";

    public static ComplexityAnalysis Analyze(IEnumerable<(string Path, string Content)> files, IndentedLanguage language)
    {
        var complexities = new List<ComplexityHotspot>();
        var highMethods = new List<ComplexityMethod>();
        var totalLines = 0;
        foreach (var (path, content) in files)
        {
            if (string.IsNullOrWhiteSpace(content)) continue;
            totalLines += CountCodeLines(content);
            foreach (var function in Functions(ReadLogicalLines(content), language))
            {
                complexities.Add(new ComplexityHotspot(path, function.Line, function.Name, function.Cyclomatic));
                if (function.Cyclomatic > ComplexityAnalyzer.HighComplexityThreshold)
                    highMethods.Add(new ComplexityMethod(path, function.Line, function.Symbol, function.Cyclomatic));
            }
        }
        return new ComplexityAnalysis(
            ComplexityAnalyzer.BuildReport(complexities, totalLines),
            ComplexityAnalyzer.DisambiguateSymbols(highMethods));
    }

    /// <summary>The logical lines of a source, blank and comment-only lines left out.</summary>
    public static IReadOnlyList<IndentedLogicalLine> ReadLogicalLines(string content)
    {
        var result = new List<IndentedLogicalLine>();
        var code = new StringBuilder();
        var physical = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var depth = 0;
        var continuing = false;
        string? tripleQuote = null;
        var startLine = 0;
        var indent = 0;
        for (var index = 0; index < physical.Length; index++)
        {
            var text = physical[index];
            var position = 0;
            if (!continuing)
            {
                var trimmed = text.TrimStart(' ', '\t');
                if (trimmed.Length == 0 || trimmed[0] == '#') continue;
                indent = Indentation(text);
                startLine = index + 1;
                code.Clear();
                position = text.Length - trimmed.Length;
            }
            else
            {
                // A continued line's own indentation is layout, not code.
                position = text.Length - text.TrimStart(' ', '\t').Length;
            }
            ScanPhysicalLine(text, position, code, ref depth, ref tripleQuote);
            var backslash = code.Length > 0 && code[^1] == '\\';
            if (backslash) code.Length--;
            if (tripleQuote is not null || depth > 0 || backslash)
            {
                // Two joined lines of code stay two tokens; a string spanning lines is one literal.
                if (tripleQuote is null) code.Append(' ');
                continuing = true;
                continue;
            }
            continuing = false;
            result.Add(new IndentedLogicalLine(startLine, indent, code.ToString().Trim()));
        }
        if (continuing && code.ToString().Trim().Length > 0)
            result.Add(new IndentedLogicalLine(startLine, indent, code.ToString().Trim()));
        return result;
    }

    private static void ScanPhysicalLine(string text, int position, StringBuilder code, ref int depth, ref string? tripleQuote)
    {
        while (position < text.Length)
        {
            if (tripleQuote is not null)
            {
                var end = FindClosingQuote(text, position, tripleQuote);
                if (end < 0) return;
                position = end + tripleQuote.Length;
                tripleQuote = null;
                code.Append("\"\"");
                continue;
            }
            var current = text[position];
            if (current == '#') return;
            if (current is '"' or '\'')
            {
                if (position + 2 < text.Length && text[position + 1] == current && text[position + 2] == current)
                {
                    tripleQuote = new string(current, 3);
                    position += 3;
                    continue;
                }
                var end = FindClosingQuote(text, position + 1, current.ToString());
                code.Append("\"\"");
                // An unterminated quote ends the line: the rest is the string it opened.
                position = end < 0 ? text.Length : end + 1;
                continue;
            }
            if (current is '(' or '[' or '{') depth++;
            else if (current is ')' or ']' or '}') depth = Math.Max(0, depth - 1);
            code.Append(current);
            position++;
        }
    }

    /// <summary>The index of the closing quote, a backslash escaping the character after it.</summary>
    private static int FindClosingQuote(string text, int position, string quote)
    {
        while (position < text.Length)
        {
            if (text[position] == '\\')
            {
                position += 2;
                continue;
            }
            if (string.CompareOrdinal(text, position, quote, 0, quote.Length) == 0) return position;
            position++;
        }
        return -1;
    }

    /// <summary>A tab advances to the next multiple of 8, as Python reads it; a file indented with tabs only or
    /// spaces only (GDScript's rule) compares the same either way.</summary>
    private static int Indentation(string text)
    {
        var column = 0;
        foreach (var character in text)
        {
            if (character == ' ') column++;
            else if (character == '\t') column = (column / 8 + 1) * 8;
            else break;
        }
        return column;
    }

    private static int CountCodeLines(string content) =>
        content.Split('\n').Count(line =>
        {
            var trimmed = line.Trim();
            return trimmed.Length > 0 && trimmed[0] != '#';
        });

    private enum FrameKind
    {
        Class,
        Function,
        Match
    }

    private sealed class Frame(FrameKind kind, int indent, string name, int line)
    {
        public FrameKind Kind { get; } = kind;
        public int Indent { get; } = indent;
        public string Name { get; } = name;
        public int Line { get; } = line;
        public int Decisions { get; set; }
        public int? ArmIndent { get; set; }
    }

    private sealed record IndentedFunction(int Line, string Name, string Symbol, int Cyclomatic);

    private static List<IndentedFunction> Functions(IReadOnlyList<IndentedLogicalLine> lines, IndentedLanguage language)
    {
        var functions = new List<IndentedFunction>();
        var stack = new List<Frame>();
        foreach (var line in lines)
        {
            while (stack.Count > 0 && stack[^1].Indent >= line.Indent)
                Close(stack, functions);
            var decisions = Decisions(line.Code, language);
            if (stack.Count > 0 && stack[^1] is { Kind: FrameKind.Match } match && language == IndentedLanguage.GdScript)
            {
                match.ArmIndent ??= line.Indent;
                if (match.ArmIndent == line.Indent) decisions++;
            }
            var function = (language == IndentedLanguage.GdScript ? GdscriptFunctionPattern() : PythonFunctionPattern()).Match(line.Code);
            if (function.Success)
            {
                var frame = new Frame(FrameKind.Function, line.Indent, function.Groups[1].Value, line.Line) { Decisions = decisions };
                stack.Add(frame);
                continue;
            }
            Charge(stack, decisions);
            var type = ClassPattern().Match(line.Code);
            if (type.Success)
                stack.Add(new Frame(FrameKind.Class, line.Indent, type.Groups[1].Value, line.Line));
            else if (language == IndentedLanguage.GdScript && MatchPattern().IsMatch(line.Code))
                stack.Add(new Frame(FrameKind.Match, line.Indent, string.Empty, line.Line));
        }
        while (stack.Count > 0) Close(stack, functions);
        return functions;
    }

    /// <summary>The decisions of a line go to the innermost function holding it; outside any function they belong
    /// to no unit.</summary>
    private static void Charge(List<Frame> stack, int decisions)
    {
        for (var index = stack.Count - 1; index >= 0; index--)
        {
            if (stack[index].Kind != FrameKind.Function) continue;
            stack[index].Decisions += decisions;
            return;
        }
    }

    private static void Close(List<Frame> stack, List<IndentedFunction> functions)
    {
        var frame = stack[^1];
        stack.RemoveAt(stack.Count - 1);
        if (frame.Kind != FrameKind.Function) return;
        var owners = stack.Where(item => item.Kind is FrameKind.Class or FrameKind.Function).Select(item => item.Name);
        var symbol = string.Join('.', owners.Append(frame.Name));
        functions.Add(new IndentedFunction(frame.Line, frame.Name, symbol, 1 + frame.Decisions));
    }

    private static int Decisions(string code, IndentedLanguage language)
    {
        if (language == IndentedLanguage.GdScript)
            return GdscriptDecisionPattern().Count(code);
        return PythonDecisionPattern().Count(code) + (PythonCasePattern().IsMatch(code) ? 1 : 0);
    }
}
