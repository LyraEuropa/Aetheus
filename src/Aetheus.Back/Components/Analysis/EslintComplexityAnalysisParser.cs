// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Aetheus.Back.Components.Analysis;

public sealed record ParsedEslintComplexityReport(
    IReadOnlyList<ParsedAnalysisFinding> Findings,
    IReadOnlyList<ParsedAnalysisMetric> Metrics);

/// <summary>
/// Reads the report of the <c>eslint-complexity</c> scanner: ESLint's JSON output for the platform's own configuration,
/// where the core <c>complexity</c> rule is set to a maximum of 0, so every function of the JavaScript and TypeScript
/// sources is reported with its cyclomatic complexity ("Function 'f' has a complexity of 7. Maximum allowed is 0.").
/// It turns them into the same measures the C# complexity step publishes (maximum, average, functions, functions over
/// the threshold), which the quality grade reads (grade.complexity.maximum), and names every function above the
/// threshold as a finding, as the C# step does. A report that holds no function measured nothing: it publishes no
/// measure, so the grade lists the complexity as missing instead of reading a 0.
/// </summary>
public static partial class EslintComplexityAnalysisParser
{
    /// <summary>The threshold of the C# complexity step (ComplexityAnalyzer.HighComplexityThreshold of the agent).</summary>
    internal const int HighComplexityThreshold = 15;

    internal const string RuleId = "javascript-complexity-high";
    private const string ToolName = "ESLint";
    private const string Language = "javascript";
    private const int MaxFunctions = 1_000_000;

    public static ParsedEslintComplexityReport Parse(string content)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 64 }); }
        catch (JsonException ex) { throw new BadRequestException($"Invalid ESLint complexity report: {ex.Message}"); }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new BadRequestException("Invalid ESLint complexity report: root must be an array.");
            var functions = new List<MeasuredFunction>();
            foreach (var file in document.RootElement.EnumerateArray())
                ReadFile(file, functions);
            return new ParsedEslintComplexityReport(
                [.. functions.Where(item => item.Complexity > HighComplexityThreshold).Select(ToFinding)],
                Metrics(functions));
        }
    }

    private static void ReadFile(JsonElement file, List<MeasuredFunction> functions)
    {
        var path = AnalysisJsonValueReader.NormalizePath(AnalysisJsonValueReader.ReadString(file, "filePath"));
        if (!file.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array) return;
        foreach (var message in messages.EnumerateArray())
        {
            // A file ESLint could not parse is a fatal message: its functions were not measured, which no measure
            // may hide (the scanner already fails on it, ESLint exiting 2).
            if (message.TryGetProperty("fatal", out var fatal) && fatal.ValueKind == JsonValueKind.True)
                throw new BadRequestException(
                    $"ESLint could not parse {path ?? "a file"}: {AnalysisJsonValueReader.ReadString(message, "message")}");
            // Only the complexity rule is configured; any other message (an inline directive the platform's
            // configuration ignores, say) is not a measure.
            if (!string.Equals(AnalysisJsonValueReader.ReadString(message, "ruleId"), "complexity", StringComparison.Ordinal))
                continue;
            var text = AnalysisJsonValueReader.ReadString(message, "message") ?? string.Empty;
            var match = ComplexityMessage().Match(text);
            if (!match.Success || !int.TryParse(match.Groups["complexity"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var complexity))
                throw new BadRequestException($"Invalid ESLint complexity message: {Truncate(text, 300)}");
            if (functions.Count >= MaxFunctions)
                throw new BadRequestException($"ESLint complexity report exceeds the maximum of {MaxFunctions} functions.");
            functions.Add(new MeasuredFunction(
                path, AnalysisJsonValueReader.ReadPositiveInt(message, "line"), match.Groups["name"].Value, complexity));
        }
    }

    private static List<ParsedAnalysisMetric> Metrics(List<MeasuredFunction> functions)
    {
        if (functions.Count == 0) return [];
        var average = Math.Round(functions.Average(item => item.Complexity), 2, MidpointRounding.AwayFromZero);
        return
        [
            Metric("complexity.cyclomatic.average", average, "score", AnalysisMetricDirection.LowerIsBetter),
            Metric("complexity.cyclomatic.maximum", functions.Max(item => item.Complexity), "score", AnalysisMetricDirection.LowerIsBetter),
            Metric("complexity.methods.total", functions.Count, "methods", AnalysisMetricDirection.Informational),
            Metric("complexity.methods.high", functions.Count(item => item.Complexity > HighComplexityThreshold), "methods", AnalysisMetricDirection.LowerIsBetter)
        ];
    }

    private static ParsedAnalysisMetric Metric(string key, double value, string unit, AnalysisMetricDirection direction) =>
        new(key, value, unit, "project", Language, null, null, ToolName, direction);

    private static ParsedAnalysisFinding ToFinding(MeasuredFunction function)
    {
        // A named function is identified by its name in its file, never by its complexity or line, which change without
        // it becoming another function (as the C# step does); an anonymous one has nothing but its line.
        var anonymous = !function.Name.Contains('\'', StringComparison.Ordinal);
        var identity = anonymous
            ? $"{function.Name}@{(function.Line ?? 0).ToString(CultureInfo.InvariantCulture)}"
            : function.Name;
        var fingerprint = Hash(string.Join('|',
            ((int)AnalysisCategory.CodeQuality).ToString(CultureInfo.InvariantCulture),
            RuleId, function.Path?.ToLowerInvariant() ?? string.Empty, identity));
        return new ParsedAnalysisFinding
        {
            Fingerprint = fingerprint,
            LocationHash = Hash($"{fingerprint}|{(function.Line ?? 0).ToString(CultureInfo.InvariantCulture)}"),
            ToolName = ToolName,
            RuleId = RuleId,
            Category = AnalysisCategory.CodeQuality,
            Severity = AnalysisSeverity.Medium,
            Confidence = AnalysisConfidence.High,
            Title = "Cyclomatic complexity above the threshold",
            Message = $"{function.Name} has a cyclomatic complexity of "
                + $"{function.Complexity.ToString(CultureInfo.InvariantCulture)}, above the threshold of "
                + $"{HighComplexityThreshold.ToString(CultureInfo.InvariantCulture)}.",
            FilePath = function.Path,
            StartLine = function.Line,
            EndLine = function.Line,
            Symbol = Truncate(function.Name, 500)
        };
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    [GeneratedRegex(@"^(?<name>.+?) has a complexity of (?<complexity>\d+)\.", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ComplexityMessage();

    private sealed record MeasuredFunction(string? Path, int? Line, string Name, int Complexity);
}
