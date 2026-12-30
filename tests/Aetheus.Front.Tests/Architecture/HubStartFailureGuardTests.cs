// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;

namespace Aetheus.Front.Tests.Architecture;

/// <summary>
/// A hub connection cancelled while it opens (the page was left) or whose transports all fail throws an
/// AggregateException of TransportFailedException, which no hand-written exception list named: it reached the
/// error boundary (E2E of 2026-11-25 and 2026-12-23). Every start of a hub connection in the front therefore sits
/// in a <c>try</c> whose catch recognises a realtime failure through <c>ExpectedFailures.IsRealtime</c> or takes
/// every exception, and a file that holds a hub connection writes no list of its own.
/// </summary>
public sealed class HubStartFailureGuardTests
{
    private static readonly Regex HubDeclaration = new(
        @"\bHubConnection\??\s+(?<name>\w+)|\b(?<name>\w+)\s*=\s*\w*[hH]ubFactory\s*\.\s*Create\s*\(", RegexOptions.Compiled);
    private static readonly Regex Start = new(
        @"\b(?<name>\w+)!?\s*\.\s*(?:StartAsync|RestartOnCurrentBackendAsync)\s*\(", RegexOptions.Compiled);
    private static readonly Regex Try = new(@"\btry\s*\{", RegexOptions.Compiled);
    private static readonly Regex Catch = new(@"\G\s*catch\b(?<signature>[^{]*)\{", RegexOptions.Compiled);
    private static readonly Regex CatchesEverything = new(@"^\s*(?:\(\s*Exception(?:\s+\w+)?\s*\))?\s*$", RegexOptions.Compiled);
    private static readonly Regex HandWrittenList = new(
        @"\bcatch\s*\([^)]*\)\s*when\s*\([^{]*?\bis\b[^{]*?\b(?:InvalidOperationException|HubException)\b[^{]*\{", RegexOptions.Compiled);

    [Fact]
    public void EveryHubStart_RecognisesARealtimeFailureThroughTheSharedSet()
    {
        var violations = new List<string>();
        var starts = 0;
        foreach (var file in RepositoryScan.Enumerate(Path.Combine(RepositoryScan.Root, "src", "Aetheus.Front"), "*.cs"))
        {
            // The restart helper starts for its callers, which are the sites checked.
            if (Path.GetFileName(file) == "HubConnectionExtensions.cs") continue;
            violations.AddRange(Violations(File.ReadAllText(file), out var found)
                .Select(violation => $"{Path.GetRelativePath(RepositoryScan.Root, file)}:{violation}"));
            starts += found;
        }

        Assert.True(starts >= 40, $"Only {starts} hub starts found: the scanner lost the sites it protects.");
        Assert.True(violations.Count == 0,
            "A hub start or hub call must be caught with ExpectedFailures.IsRealtime (see ExpectedFailures.cs), never with a list of its own:\n  "
            + string.Join("\n  ", violations));
    }

    [Theory]
    [InlineData("try { await hub.StartAsync(); } catch (Exception ex) when (ExpectedFailures.IsRealtime(ex)) { Log(ex); }", 0)]
    [InlineData("try { await hub.StartAsync(); } catch (Exception ex) { Log(ex); }", 0)]
    [InlineData("try { try { await hub.StartAsync(); } finally { Release(); } } catch (Exception ex) { Log(ex); }", 0)]
    [InlineData("await hub.StartAsync();", 1)]
    [InlineData("try { await hub.StartAsync(); } catch (HttpRequestException ex) { Log(ex); }", 1)]
    [InlineData("try { Prepare(); } catch (Exception ex) { Log(ex); } await hub.StartAsync();", 1)]
    [InlineData("try { await hub.StartAsync(); } catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException) { Log(ex); }", 2)]
    [InlineData("// await hub.StartAsync();", 0)]
    public void TheScanner_SeesAnUnprotectedStart_AndAHandWrittenList(string body, int expected) =>
        Assert.Equal(expected, Violations($"HubConnection hub;\nasync Task Run() {{\n{body}\n}}", out _).Count);

    private static List<string> Violations(string source, out int starts)
    {
        starts = 0;
        var masked = SourceMasker.MaskCommentsAndStrings(source);
        var hubs = HubDeclaration.Matches(masked).Select(match => match.Groups["name"].Value).ToHashSet(StringComparer.Ordinal);
        if (hubs.Count == 0) return [];

        var violations = HandWrittenList.Matches(masked)
            .Select(match => $"{LineAt(masked, match.Index)} lists the realtime exceptions by hand").ToList();
        var protectedRanges = ProtectedRanges(masked);
        foreach (var start in Start.Matches(masked).Where(match => hubs.Contains(match.Groups["name"].Value)))
        {
            starts++;
            if (!protectedRanges.Any(range => start.Index > range.Open && start.Index < range.Close))
                violations.Add($"{LineAt(masked, start.Index)} {start.Value.Trim()}) has no realtime catch");
        }
        return violations;
    }

    private static List<(int Open, int Close)> ProtectedRanges(string source)
    {
        var ranges = new List<(int Open, int Close)>();
        foreach (var match in Try.Matches(source).Cast<Match>())
        {
            var open = match.Index + match.Length - 1;
            var close = ClosingBrace(source, open);
            var cursor = close + 1;
            for (var clause = Catch.Match(source, cursor); clause.Success; clause = Catch.Match(source, cursor))
            {
                var signature = clause.Groups["signature"].Value;
                if (signature.Contains("ExpectedFailures.IsRealtime(", StringComparison.Ordinal) || CatchesEverything.IsMatch(signature))
                    ranges.Add((open, close));
                cursor = ClosingBrace(source, clause.Index + clause.Length - 1) + 1;
            }
        }
        return ranges;
    }

    private static int ClosingBrace(string source, int open)
    {
        var depth = 0;
        for (var index = open; index < source.Length; index++)
        {
            if (source[index] == '{') depth++;
            else if (source[index] == '}' && --depth == 0) return index;
        }
        return source.Length - 1;
    }

    private static int LineAt(string source, int index) => 1 + source.AsSpan(0, index).Count('\n');
}
