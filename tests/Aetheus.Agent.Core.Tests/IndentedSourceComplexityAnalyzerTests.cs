// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Operations;

namespace Aetheus.Agent.Core.Tests;

public sealed class IndentedSourceComplexityAnalyzerTests
{
    [Fact]
    public void Gdscript_CountsBranchesLoopsShortCircuitsAndMatchArms()
    {
        const string source = """
            class_name Rules
            extends RefCounted

            # if while for and or: a comment is not code
            static func score(values: Array, strict: bool) -> int:
            	var total := 0
            	for value in values:
            		if value > 10 and strict:
            			total += 2
            		elif value > 5 or not strict:
            			total += 1
            	while total > 100 && strict:
            		total -= 1
            	var label := "if or and while" if strict else "none"
            	match total:
            		0:
            			return 0
            		1, 2:
            			return 1
            		_:
            			return total


            func plain() -> void:
            	print("for while if")
            """;

        var analysis = IndentedSourceComplexityAnalyzer.Analyze([("rules.gd", source)], IndentedLanguage.GdScript);

        var functions = analysis.Report.Hotspots.ToDictionary(item => item.Member, item => item.Cyclomatic);
        // 1 + for + if + and + elif + or + while + && + the conditional if + three match arms.
        Assert.Equal(12, functions["score"]);
        Assert.Equal(1, functions["plain"]);
        Assert.Equal(2, analysis.Report.TotalMethods);
        Assert.Equal(12, analysis.Report.MaxCyclomatic);
        Assert.Empty(analysis.HighMethods);
    }

    [Fact]
    public void Gdscript_InnerClassAndAnnotatedFunctionsAreQualified_AndOverTheThresholdIsAFinding()
    {
        var branches = string.Concat(Enumerable.Range(0, 16).Select(index => $"\tif value == {index}:\n\t\treturn {index}\n"));
        var source = "extends Node\n\nclass Inner:\n\t@rpc(\"any_peer\") func pick(value: int) -> int:\n"
            + branches.Replace("\t", "\t\t", StringComparison.Ordinal) + "\t\treturn -1\n\n@warning_ignore(\"unused\")\nstatic func helper() -> void:\n\tpass\n";

        var analysis = IndentedSourceComplexityAnalyzer.Analyze([("inner.gd", source)], IndentedLanguage.GdScript);

        var finding = Assert.Single(analysis.HighMethods);
        Assert.Equal("Inner.pick", finding.Symbol);
        Assert.Equal(17, finding.Cyclomatic);
        Assert.Equal(4, finding.Line);
        Assert.Contains(analysis.Report.Hotspots, item => item.Member == "helper" && item.Cyclomatic == 1);
    }

    [Fact]
    public void Python_CountsExceptCaseAndComprehensions_NestedFunctionsAreTheirOwnUnit()
    {
        const string source = """
            import sys


            def outer(items):
                \"\"\"if for while: a docstring is not code.\"\"\"
                def inner(item):
                    return item if item else None
                try:
                    values = [inner(i) for i in items if i]
                except ValueError:
                    return []
                except (KeyError,
                        IndexError):
                    return None
                match len(values):
                    case 0:
                        return []
                    case _:
                        return values


            async def fetch(url):
                return url or sys.argv[0]
            """;

        var analysis = IndentedSourceComplexityAnalyzer.Analyze([("tool.py", source)], IndentedLanguage.Python);

        var functions = analysis.Report.Hotspots.ToDictionary(item => item.Member, item => item.Cyclomatic);
        // inner: 1 + the conditional if.
        Assert.Equal(2, functions["inner"]);
        // outer: 1 + comprehension for + comprehension if + two except + two case.
        Assert.Equal(7, functions["outer"]);
        Assert.Equal(2, functions["fetch"]);
    }

    [Fact]
    public void LogicalLines_JoinBracketsBackslashesAndTripleQuotes_AndDropStringsAndComments()
    {
        const string source = "var a = [1,\n\t2] # if\nvar b = 1 + \\\n\t2\nvar c = \"\"\"if\nfor\"\"\"\n# while\nvar d = 'or' # and\n";

        var lines = IndentedSourceComplexityAnalyzer.ReadLogicalLines(source);

        Assert.Equal(["var a = [1, 2]", "var b = 1 +  2", "var c = \"\"", "var d = \"\""], lines.Select(line => line.Code));
        Assert.Equal([1, 3, 5, 8], lines.Select(line => line.Line));
    }
}
