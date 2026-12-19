// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Agent.Core.Executors;
using Aetheus.Agent.Core.Operations;
using Aetheus.Agent.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// A complexity step publishes one <c>architecture.cycles</c>, whatever languages it measures: with C# and GDScript in
/// the same step, the sum of the C# project cycles and the GDScript module cycles, published once with the GDScript
/// architecture (ProjectCycleShare). The real executor runs on real files; only the control plane is a double.
/// </summary>
public sealed class ComplexityArchitectureCyclesTests : IDisposable
{
    // Two scripts that reference each other across two top-level folders: one GDScript module cycle.
    private static readonly (string Path, string Content)[] s_gdscriptCycle =
    [
        ("game/project.godot", "config_version=5\n"),
        ("game/scripts/player.gd", "class_name Player\nextends Node\nfunc hit(by: Enemy) -> void:\n\tpass\n"),
        ("game/ui/enemy.gd", "class_name Enemy\nextends \"res://scripts/player.gd\"\n"),
    ];

    private static readonly (string Path, string Content)[] s_csharp =
    [
        ("src/Sample.cs", "namespace Sample;\npublic sealed class C { public int M(int x) => x > 0 ? 1 : 0; }\n"),
    ];

    private readonly string _root = Directory.CreateTempSubdirectory("aetheus-cycles-").FullName;
    private readonly List<PublishAnalysisReportRequest> _published = [];
    private readonly List<string> _output = [];

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task CSharpAndGdscript_PublishOneArchitectureCycles_TheSumOfBothLanguages()
    {
        var result = await RunAsync("csharp,gdscript", [.. s_csharp, .. s_gdscriptCycle]);

        Assert.Equal(0, result.ExitCode);
        var cycles = Assert.Single(CycleMetrics());
        Assert.Equal(1, cycles.GetProperty("value").GetDouble());
        Assert.Equal("csharp,gdscript", cycles.GetProperty("language").GetString());
        Assert.Contains(_published, request => request.ScannerKey == "dotnet-architecture-metrics");
        Assert.Contains(_published, request => request.ScannerKey == SourceComplexityPublisher.ArchitectureMetricsKey);
    }

    [Fact]
    public async Task GdscriptAlone_PublishesItsModuleCycles()
    {
        var result = await RunAsync("gdscript", s_gdscriptCycle);

        Assert.Equal(0, result.ExitCode);
        var cycles = Assert.Single(CycleMetrics());
        Assert.Equal(1, cycles.GetProperty("value").GetDouble());
        Assert.Equal("gdscript", cycles.GetProperty("language").GetString());
    }

    [Fact]
    public async Task CSharpAlone_PublishesItsProjectCycles_AsBefore()
    {
        var result = await RunAsync(null, s_csharp);

        Assert.Equal(0, result.ExitCode);
        var cycles = Assert.Single(CycleMetrics());
        Assert.Equal("csharp", cycles.GetProperty("language").GetString());
        Assert.DoesNotContain(_published, request => request.ScannerKey == SourceComplexityPublisher.ArchitectureMetricsKey);
    }

    [Fact]
    public async Task GdscriptArchitectureMetricsNotRecorded_FailsTheStepAndSaysSo()
    {
        var result = await RunAsync("gdscript", s_gdscriptCycle, refusedKey: SourceComplexityPublisher.ArchitectureMetricsKey);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("GDScript architecture metrics publication returned no result.", _output);
        Assert.DoesNotContain(_published, request => request.ScannerKey == SourceComplexityPublisher.ArchitectureFindingsKey);
    }

    private async Task<ExecutorResult> RunAsync(
        string? languages, IEnumerable<(string Path, string Content)> files, string? refusedKey = null)
    {
        foreach (var (path, content) in files)
        {
            var full = Path.Combine(_root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, content, TestContext.Current.CancellationToken);
        }
        var api = Substitute.For<IServerApiClient>();
        api.UploadArtifactAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<Stream>(), Arg.Any<CancellationToken>())
            .Returns(new PipelineArtifactDto { Id = 101 });
        api.PublishAnalysisReportAsync(Arg.Any<int>(), Arg.Any<PublishAnalysisReportRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.ArgAt<PublishAnalysisReportRequest>(1);
                if (request.ScannerKey == refusedKey) return (AnalysisReportDto?)null;
                _published.Add(request);
                return new AnalysisReportDto { GateStatus = AnalysisGateStatus.Passed };
            });
        var env = new Dictionary<string, string> { ["AETHEUS_RUN_ID"] = "42", ["AETHEUS_WORKING_DIR"] = _root };
        if (languages is not null) env[PipelineQualityPublisher.LanguagesVariable] = languages;
        return await new PipelineArtifactOperationExecutor(
                api, NullLogger<PipelineArtifactOperationExecutor>.Instance, TimeProvider.System)
            .ExecuteAsync(OperationKind.PipelinePublishComplexity, string.Empty, env, 60,
                (line, _) => { _output.Add(line); return Task.CompletedTask; }, TestContext.Current.CancellationToken);
    }

    /// <summary>Every <c>architecture.cycles</c> metric of every metrics report the step published.</summary>
    private List<JsonElement> CycleMetrics() =>
    [
        .. _published
            .Where(request => request.Format == AnalysisReportFormat.MetricsJson)
            .SelectMany(request => JsonDocument.Parse(request.ReportContent!).RootElement.GetProperty("metrics").EnumerateArray())
            .Where(metric => metric.GetProperty("key").GetString() == "architecture.cycles")
            .Select(metric => metric.Clone())
    ];
}
