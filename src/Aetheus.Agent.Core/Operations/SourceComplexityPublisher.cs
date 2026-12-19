// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text.Json;

namespace Aetheus.Agent.Core.Operations;

/// <summary>
/// The complexity step for the languages measured from their source text (<see cref="IndentedLanguage"/>): GDScript
/// and Python. It publishes, like the C# path of <see cref="PipelineQualityPublisher"/>, the complexity metrics the
/// quality grade reads (<c>complexity.cyclomatic.maximum</c> per language, report <see cref="MetricsKey"/>), one
/// finding per function over <see cref="ComplexityAnalyzer.HighComplexityThreshold"/> (report
/// <see cref="FindingsKey"/>, ADR-056), and for GDScript the architecture metrics (<c>architecture.cycles</c>, one per
/// step: with C# measured by the same step, the sum of both languages, see <see cref="ProjectCycleShare"/>) and
/// the cycle findings of <see cref="GdscriptArchitectureAnalyzer"/>. A language asked for with no source file fails
/// the step: an unmeasured language never reads as a measured one.
/// Read: every file of the language under the step's directory, except the directories whose name starts with a dot
/// (tool state: <c>.git</c>, <c>.godot</c>, agent folders), <c>bin</c>, <c>obj</c>, <c>node_modules</c>,
/// <c>__pycache__</c>, and the <c>addons</c> directory of a Godot project (the engine's vendored plugin folder,
/// third-party code as <c>node_modules</c> is). The files left out that way are counted in the log.
/// </summary>
internal static class SourceComplexityPublisher
{
    internal const string MetricsKey = "source-metrics";
    internal const string FindingsKey = "source-complexity";
    internal const string ArchitectureMetricsKey = "source-architecture-metrics";
    internal const string ArchitectureFindingsKey = "source-architecture";
    internal const string ToolName = "Aetheus source metrics";
    private const string GodotProjectFile = "project.godot";
    private const string GodotAddonsDirectory = "addons";
    private const int MaxSourceFiles = 20_000;
    private const long MaxSourceBytes = 256L * 1024 * 1024;
    private static readonly string[] s_skipDirectories = ["bin", "obj", "node_modules", "__pycache__"];

    private static string ToolVersion =>
        typeof(SourceComplexityPublisher).Assembly.GetName().Version?.ToString() ?? "unknown";

    public static async Task<ExecutorResult> PublishAsync(
        IServerApiClient apiClient, ILogger logger, TimeProvider timeProvider, IReadOnlyDictionary<string, string> envVars,
        IReadOnlyList<IndentedLanguage> languages, int? csharpProjectCycles, Func<string, TaskLogLevel, Task> onOutput,
        CancellationToken ct)
    {
        var context = await PipelinePublicationContext.CreateAsync(envVars, timeProvider, onOutput).ConfigureAwait(false);
        if (context is null) return new ExecutorResult(-1, false);
        var (runId, stageName, baseDirectory, startedAt) = context;
        var measured = new Measurements();
        foreach (var language in languages)
            if (!await MeasureAsync(baseDirectory, language, measured, onOutput).ConfigureAwait(false))
                return new ExecutorResult(1, false);
        try
        {
            var published = await PublishComplexityAsync(apiClient, timeProvider, runId, stageName, baseDirectory,
                measured, startedAt, onOutput, ct).ConfigureAwait(false);
            if (!published) return new ExecutorResult(1, false);
            if (measured.Architecture.Count > 0
                && !await PublishArchitectureAsync(apiClient, timeProvider, runId, stageName, measured.Architecture,
                    csharpProjectCycles, startedAt, onOutput, ct).ConfigureAwait(false))
                return new ExecutorResult(1, false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to publish source complexity for run {RunId}", runId);
            await onOutput($"Complexity publish failed: {ex.Message}", TaskLogLevel.Error).ConfigureAwait(false);
            return new ExecutorResult(-1, false);
        }
        return await WithinBudgetAsync(envVars, measured, onOutput).ConfigureAwait(false)
            ? new ExecutorResult(0, false)
            : new ExecutorResult(1, false);
    }

    /// <summary>What the languages of one step measured, published together.</summary>
    private sealed class Measurements
    {
        public List<object> Metrics { get; } = [];
        public List<ComplexityMethod> HighMethods { get; } = [];
        public List<ComplexityHotspot> Hotspots { get; } = [];
        public List<(string Root, ArchitectureReport Report)> Architecture { get; } = [];
    }

    /// <summary>Reads and measures one language; false (said on the log) when it has nothing to measure or too much.</summary>
    private static async Task<bool> MeasureAsync(
        string baseDirectory, IndentedLanguage language, Measurements measured, Func<string, TaskLogLevel, Task> onOutput)
    {
        var load = Load(baseDirectory, language);
        var name = IndentedSourceComplexityAnalyzer.LanguageName(language);
        var refusal = load.Error
            ?? (load.Files.Count == 0 ? $"No {name} source file found - failing (complexity step analyzed nothing for {name})." : null);
        if (refusal is not null)
        {
            await onOutput(refusal, TaskLogLevel.Error).ConfigureAwait(false);
            return false;
        }
        if (load.Vendored > 0)
            await onOutput($"{load.Vendored} {name} files of Godot addons/ directories are vendored plugins: not measured.",
                TaskLogLevel.Info).ConfigureAwait(false);
        var analysis = IndentedSourceComplexityAnalyzer.Analyze(load.Files.Select(file => (file.Path, file.Content)), language);
        var report = analysis.Report;
        await onOutput(
            $"{name}: analyzed {load.Files.Count} files · {report.TotalMethods} functions · avg CC {report.AvgCyclomatic} · max CC {report.MaxCyclomatic} · {report.HighComplexityMethods} over {ComplexityAnalyzer.HighComplexityThreshold} · {report.TotalLinesOfCode} LOC",
            TaskLogLevel.Info).ConfigureAwait(false);
        foreach (var hotspot in report.Hotspots.Take(10))
            await onOutput($"Complexity hotspot: CC {hotspot.Cyclomatic} · {hotspot.Path}:{hotspot.Line} · {hotspot.Member}",
                hotspot.Cyclomatic > 25 ? TaskLogLevel.Warning : TaskLogLevel.Info).ConfigureAwait(false);
        measured.Metrics.AddRange(Metrics(report, name));
        measured.HighMethods.AddRange(analysis.HighMethods);
        measured.Hotspots.AddRange(report.Hotspots);
        if (language == IndentedLanguage.GdScript)
            measured.Architecture.AddRange(load.Files.GroupBy(file => file.ProjectRoot, StringComparer.Ordinal)
                .Select(project => (project.Key, GdscriptArchitectureAnalyzer.Analyze(
                    [.. project.Select(file => (file.RelativePath, file.Content))]))));
        return true;
    }

    /// <summary>The AETHEUS_MAX_COMPLEXITY budget of the C# path, applied to every function measured here.</summary>
    private static async Task<bool> WithinBudgetAsync(
        IReadOnlyDictionary<string, string> envVars, Measurements measured, Func<string, TaskLogLevel, Task> onOutput)
    {
        if (!envVars.TryGetValue("AETHEUS_MAX_COMPLEXITY", out var maximumText)
            || !int.TryParse(maximumText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maximum))
            return true;
        var worst = measured.Hotspots.MaxBy(item => item.Cyclomatic);
        if (worst is null || worst.Cyclomatic <= maximum) return true;
        await onOutput($"Complexity budget exceeded: max CC {worst.Cyclomatic} > {maximum} at {worst.Path}:{worst.Line} ({worst.Member})",
            TaskLogLevel.Error).ConfigureAwait(false);
        return false;
    }

    private static IEnumerable<object> Metrics(ComplexityReport report, string language) =>
    [
        new { key = "complexity.cyclomatic.average", value = report.AvgCyclomatic, unit = "score", scope = "project", language, toolName = ToolName, direction = "LowerIsBetter" },
        new { key = "complexity.cyclomatic.maximum", value = (double)report.MaxCyclomatic, unit = "score", scope = "project", language, toolName = ToolName, direction = "LowerIsBetter" },
        new { key = "complexity.methods.total", value = (double)report.TotalMethods, unit = "methods", scope = "project", language, toolName = ToolName, direction = "Informational" },
        new { key = "complexity.methods.high", value = (double)report.HighComplexityMethods, unit = "methods", scope = "project", language, toolName = ToolName, direction = "LowerIsBetter" },
        new { key = "loc.total", value = (double)report.TotalLinesOfCode, unit = "lines", scope = "project", language, toolName = ToolName, direction = "Informational" }
    ];

    private static async Task<bool> PublishComplexityAsync(
        IServerApiClient apiClient, TimeProvider timeProvider, int runId, string? stageName, string baseDirectory,
        Measurements measured, DateTime startedAt,
        Func<string, TaskLogLevel, Task> onOutput, CancellationToken ct)
    {
        var metricsJson = JsonSerializer.Serialize(new
        {
            metrics = measured.Metrics,
            hotspots = measured.Hotspots.OrderByDescending(item => item.Cyclomatic).Take(100)
        });
        var metricsArtifact = await AnalysisArtifactUploader.UploadTextAsync(
            apiClient, runId, "analysis-source-metrics", stageName, "source-metrics.json", metricsJson, ct).ConfigureAwait(false);
        var metricsReport = await apiClient.PublishAnalysisReportAsync(runId, new PublishAnalysisReportRequest
        {
            ScannerKey = MetricsKey,
            ScannerName = ToolName,
            ScannerVersion = ToolVersion,
            Category = AnalysisCategory.CodeQuality,
            Status = AnalysisReportStatus.Passed,
            Format = AnalysisReportFormat.MetricsJson,
            ReportContent = metricsJson,
            ReportPath = "source-metrics.json",
            PipelineArtifactId = metricsArtifact,
            StageName = stageName,
            StartedAt = startedAt,
            CompletedAt = timeProvider.GetUtcNow().UtcDateTime
        }, ct).ConfigureAwait(false);
        if (metricsReport is null)
        {
            await onOutput("Complexity analysis publication returned no result.", TaskLogLevel.Error).ConfigureAwait(false);
            return false;
        }
        var highMethods = measured.HighMethods;
        var sarif = ComplexityFindingsPublisher.BuildSarif(baseDirectory, highMethods);
        var findingsArtifact = await AnalysisArtifactUploader.UploadTextAsync(
            apiClient, runId, "analysis-source-complexity", stageName, "source-complexity.sarif", sarif, ct).ConfigureAwait(false);
        var findings = await apiClient.PublishAnalysisReportAsync(runId, new PublishAnalysisReportRequest
        {
            ScannerKey = FindingsKey,
            ScannerName = ToolName,
            ScannerVersion = ToolVersion,
            Category = AnalysisCategory.CodeQuality,
            Status = highMethods.Count == 0 ? AnalysisReportStatus.Passed : AnalysisReportStatus.Failed,
            Format = AnalysisReportFormat.Sarif,
            ReportContent = sarif,
            ReportPath = "source-complexity.sarif",
            PipelineArtifactId = findingsArtifact,
            StageName = stageName,
            StartedAt = startedAt,
            CompletedAt = timeProvider.GetUtcNow().UtcDateTime
        }, ct).ConfigureAwait(false);
        if (findings is null)
        {
            await onOutput("Complexity findings publication returned no result.", TaskLogLevel.Error).ConfigureAwait(false);
            return false;
        }
        await onOutput($"Complexity metrics and findings published: {highMethods.Count} functions over {ComplexityAnalyzer.HighComplexityThreshold}.",
            TaskLogLevel.Info).ConfigureAwait(false);
        return true;
    }

    private static async Task<bool> PublishArchitectureAsync(
        IServerApiClient apiClient, TimeProvider timeProvider, int runId, string? stageName,
        List<(string Root, ArchitectureReport Report)> projects, int? csharpProjectCycles, DateTime startedAt,
        Func<string, TaskLogLevel, Task> onOutput, CancellationToken ct)
    {
        string[] graphNames = [GdscriptArchitectureAnalyzer.ScriptGraph, GdscriptArchitectureAnalyzer.FolderGraph, GdscriptArchitectureAnalyzer.ModuleGraph];
        var moduleCycles = projects.Sum(project => project.Report.Graphs[GdscriptArchitectureAnalyzer.ModuleGraph].Cycles.Count);
        // The step's single architecture.cycles (ProjectCycleShare): the GDScript module cycles, plus the C# project
        // cycles when the same step measured C#, whose path then left this metric out.
        var metrics = graphNames
            .Select(graph => new { key = $"architecture.cycles.{graph}", value = (double)projects.Sum(project => project.Report.Graphs[graph].Cycles.Count), unit = "cycles", scope = graph, language = "gdscript", toolName = ToolName, direction = "LowerIsBetter" })
            .Append(new
            {
                key = "architecture.cycles",
                value = (double)(moduleCycles + (csharpProjectCycles ?? 0)),
                unit = "cycles",
                scope = "project",
                language = csharpProjectCycles is null ? "gdscript" : "csharp,gdscript",
                toolName = ToolName,
                direction = "LowerIsBetter"
            })
            .ToList();
        var metricsJson = JsonSerializer.Serialize(new { metrics });
        var metricsArtifact = await AnalysisArtifactUploader.UploadTextAsync(apiClient, runId,
            "analysis-source-architecture-metrics", stageName, "source-architecture-metrics.json", metricsJson, ct).ConfigureAwait(false);
        var metricsReport = await apiClient.PublishAnalysisReportAsync(runId, new PublishAnalysisReportRequest
        {
            ScannerKey = ArchitectureMetricsKey,
            ScannerName = ToolName,
            ScannerVersion = ToolVersion,
            Category = AnalysisCategory.Architecture,
            Status = AnalysisReportStatus.Passed,
            Format = AnalysisReportFormat.MetricsJson,
            ReportContent = metricsJson,
            ReportPath = "source-architecture-metrics.json",
            PipelineArtifactId = metricsArtifact,
            StageName = stageName,
            StartedAt = startedAt,
            CompletedAt = timeProvider.GetUtcNow().UtcDateTime
        }, ct).ConfigureAwait(false);
        if (metricsReport is null)
        {
            await onOutput("GDScript architecture metrics publication returned no result.", TaskLogLevel.Error).ConfigureAwait(false);
            return false;
        }
        var violations = projects.SelectMany(project => project.Report.Violations).ToList();
        var sarif = JsonSerializer.Serialize(new
        {
            version = "2.1.0",
            runs = new[]
            {
                new
                {
                    tool = new
                    {
                        driver = new
                        {
                            name = ToolName,
                            rules = violations.Select(item => item.RuleId).Distinct(StringComparer.Ordinal)
                                .Select(id => new { id, shortDescription = new { text = "GDScript dependency cycle" } })
                        }
                    },
                    results = violations.Select(CycleResult)
                }
            }
        });
        var findingsArtifact = await AnalysisArtifactUploader.UploadTextAsync(apiClient, runId,
            "analysis-source-architecture", stageName, "source-architecture.sarif", sarif, ct).ConfigureAwait(false);
        var findings = await apiClient.PublishAnalysisReportAsync(runId, new PublishAnalysisReportRequest
        {
            ScannerKey = ArchitectureFindingsKey,
            ScannerName = ToolName,
            ScannerVersion = ToolVersion,
            Category = AnalysisCategory.Architecture,
            Status = violations.Count == 0 ? AnalysisReportStatus.Passed : AnalysisReportStatus.Failed,
            Format = AnalysisReportFormat.Sarif,
            ReportContent = sarif,
            ReportPath = "source-architecture.sarif",
            PipelineArtifactId = findingsArtifact,
            StageName = stageName,
            StartedAt = startedAt,
            CompletedAt = timeProvider.GetUtcNow().UtcDateTime
        }, ct).ConfigureAwait(false);
        if (findings is null)
        {
            await onOutput("GDScript architecture findings publication returned no result.", TaskLogLevel.Error).ConfigureAwait(false);
            return false;
        }
        await onOutput(
            $"GDScript architecture published: {string.Join(", ", graphNames.Select(graph => $"{graph}={projects.Sum(project => project.Report.Graphs[graph].Cycles.Count)} cycles"))}; architecture.cycles={moduleCycles + (csharpProjectCycles ?? 0)}; {violations.Count} findings.",
            TaskLogLevel.Info).ConfigureAwait(false);
        return true;
    }

    /// <summary>A cycle group keeps the identity of its graph and smallest member, as the C# architecture findings do.</summary>
    private static Dictionary<string, object> CycleResult(ArchitectureViolation item)
    {
        var result = new Dictionary<string, object>
        {
            ["ruleId"] = item.RuleId,
            ["level"] = "warning",
            ["message"] = new { text = item.Message },
            ["properties"] = new { severity = "Medium", confidence = "High" },
            ["logicalLocations"] = new[] { new { fullyQualifiedName = $"{item.Source}->{item.Target}" } }
        };
        if (item.Identity is null) return result;
        var anchor = item.Identity[(item.Identity.IndexOf(':', StringComparison.Ordinal) + 1)..];
        result["partialFingerprints"] = new Dictionary<string, string> { ["aetheus/identity"] = $"gdscript-{item.Identity}" };
        result["locations"] = new[] { new { logicalLocations = new[] { new { fullyQualifiedName = anchor } } } };
        return result;
    }

    internal sealed record SourceFile(string Path, string Content, string ProjectRoot, string RelativePath);

    internal sealed record SourceLoad(List<SourceFile> Files, int Vendored, string? Error);

    /// <summary>The sources of one language, each with the Godot project it belongs to (the nearest folder holding
    /// <c>project.godot</c>, else the step's directory) and its path relative to that project.</summary>
    internal static SourceLoad Load(string baseDirectory, IndentedLanguage language)
    {
        var files = new List<SourceFile>();
        var vendored = 0;
        long bytes = 0;
        if (!Directory.Exists(baseDirectory)) return new SourceLoad(files, 0, null);
        foreach (var path in Directory.EnumerateFiles(baseDirectory, "*" + IndentedSourceComplexityAnalyzer.Extension(language), SearchOption.AllDirectories))
        {
            if (Skipped(baseDirectory, path)) continue;
            var root = ProjectRoot(baseDirectory, path);
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (language == IndentedLanguage.GdScript && relative.StartsWith(GodotAddonsDirectory + "/", StringComparison.Ordinal)
                && File.Exists(Path.Combine(root, GodotProjectFile)))
            {
                vendored++;
                continue;
            }
            if (files.Count >= MaxSourceFiles)
                return new SourceLoad(files, vendored, $"Source analysis refused more than {MaxSourceFiles} files.");
            var length = new FileInfo(path).Length;
            if (bytes + length > MaxSourceBytes)
                return new SourceLoad(files, vendored, $"Source analysis refused more than {MaxSourceBytes / (1024 * 1024)} Mo of source.");
            bytes += length;
            files.Add(new SourceFile(path, File.ReadAllText(path), root, relative));
        }
        files.Sort((left, right) => string.CompareOrdinal(left.Path, right.Path));
        return new SourceLoad(files, vendored, null);
    }

    private static bool Skipped(string baseDirectory, string path)
    {
        var segments = Path.GetRelativePath(baseDirectory, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return segments.Take(segments.Length - 1).Any(segment =>
            segment.StartsWith('.') || s_skipDirectories.Contains(segment, StringComparer.OrdinalIgnoreCase));
    }

    private static string ProjectRoot(string baseDirectory, string path)
    {
        var root = Path.GetFullPath(baseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var directory = Path.GetDirectoryName(Path.GetFullPath(path)); directory is not null && directory.Length >= root.Length;
             directory = Path.GetDirectoryName(directory))
        {
            if (File.Exists(Path.Combine(directory, GodotProjectFile))) return directory;
        }
        return root;
    }
}
