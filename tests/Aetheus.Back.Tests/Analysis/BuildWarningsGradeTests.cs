// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Aetheus.Agent.Core.Functions;
using Aetheus.Agent.Core.Operations;
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Aetheus.Back.Tests.Pipelines;

namespace Aetheus.Back.Tests.Analysis;

/// <summary>
/// ADR-067 (user decision 2026-12-26: a grade A means perfect), end to end on a real project: the shipped CI step compiles
/// it with the real .NET SDK, the agent function the CI template names reads the kept log, and the SARIF log is parsed and
/// graded by the rule the shipped quality template carries. One warning is a B, none is an A, no log is not measured.
/// </summary>
public sealed class BuildWarningsGradeTests
{
    private const string RuleKey = "grade.build.warnings";

    [Theory]
    [InlineData("")]
    [InlineData("--tl:on")]
    [InlineData("-v quiet")]
    [InlineData("-m -clp:ForceConsoleColor")]
    public async Task OneWarningOfARealBuild_IsAB_AndItsCorrectionAnA(string options)
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("build-warnings-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "Demo.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>\n", ct);
            await File.WriteAllTextAsync(Path.Combine(root, "Thing.cs"), "class Thing\n{\n    void Do() { int unused; }\n}\n", ct);

            var dirty = await BuildAndCollectAsync(root, options, ct);

            var finding = Assert.Single(SarifAnalysisParser.Parse(dirty!, AnalysisCategory.BuildWarnings));
            Assert.Equal(("CS0168", "Thing.cs", 3), (finding.RuleId, finding.FilePath, finding.StartLine));
            Assert.Equal(AnalysisGrade.B, (await GradeAsync(dirty)).Grade);

            await File.WriteAllTextAsync(Path.Combine(root, "Thing.cs"), "class Thing\n{\n    void Do() { }\n}\n", ct);

            var clean = await BuildAndCollectAsync(root, options, ct);

            Assert.Empty(SarifAnalysisParser.Parse(clean!, AnalysisCategory.BuildWarnings));
            Assert.Equal(AnalysisGrade.A, (await GradeAsync(clean)).Grade);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(0, AnalysisGrade.A)]
    [InlineData(1, AnalysisGrade.B)]
    [InlineData(5, AnalysisGrade.B)]
    [InlineData(6, AnalysisGrade.C)]
    [InlineData(20, AnalysisGrade.C)]
    [InlineData(21, AnalysisGrade.D)]
    [InlineData(5000, AnalysisGrade.D)]
    public async Task TheGradeFallsWithTheNumberOfWarnings_NeverBelowD(int warnings, AnalysisGrade expected) =>
        Assert.Equal(expected, (await GradeAsync(Sarif(warnings))).Grade);

    [Fact]
    public async Task ARunWithoutTheReport_IsNotMeasured_NeverZeroWarning()
    {
        var measure = await GradeAsync(null);

        Assert.Null(measure.ObservedValue);
        Assert.Null(measure.Grade);
    }

    [Fact]
    public async Task TheExitCodeAndBothStreamsOfTheProjectCommands_AreTheirOwn()
    {
        var root = Directory.CreateTempSubdirectory("build-warnings-").FullName;
        try
        {
            var (exitCode, output, errors) = await RunCiStepAsync(root, "echo said; echo complained >&2; exit 7", TestContext.Current.CancellationToken);

            Assert.Equal(7, exitCode);
            Assert.Contains("said", output, StringComparison.Ordinal);
            Assert.DoesNotContain("complained", output, StringComparison.Ordinal);
            Assert.Contains("complained", errors, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    public static TheoryData<bool, bool> AgentsAndSystems => new() { { false, false }, { false, true }, { true, false }, { true, true } };

    /// <summary>The roll-out: a project takes the new templates while an agent is still older than the function. Its CI stays
    /// green, its log says why nothing is measured, and the grade says it beside the missing measure. An agent that has the
    /// function runs it, and a failure of the function there is a failure of the CI.</summary>
    [Theory]
    [MemberData(nameof(AgentsAndSystems))]
    public async Task AnAgentOlderThanTheFunction_IsNotMeasured_AndTheLogAndTheGradeSayWhy(bool upToDate, bool windowsTwin)
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("build-warnings-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, ".pipeline-build-logs"));
            Directory.CreateDirectory(Path.Combine(root, ".pipeline-artifacts"));
            var suffix = windowsTwin ? " (Windows)" : string.Empty;
            var agent = Agent(upToDate);

            var check = await RunStepAsync(root, "ci", "Check that this agent reads the build warnings" + suffix, agent, [], ct);

            Assert.Equal(0, check.ExitCode);
            var collect = Assert.Single(Steps("ci"), step => step.Function == PipelineBuildFunctions.CollectBuildWarnings.Name);
            Assert.Equal(upToDate, ShippedTemplateResolution.Met(collect.Condition, agent));
            Assert.False(collect.ContinueOnError);

            var quality = await RunStepAsync(root, "quality", "Run project quality commands" + suffix, agent, [], ct);

            Assert.Equal(0, quality.ExitCode);
            var measure = await GradeAsync(null,
                [JsonSerializer.Serialize(new Dictionary<string, string> { [ReportVariableName] = ReportVariable(quality.Output)! })]);

            Assert.Null(measure.Grade);
            Assert.Equal(upToDate ? null : AnalysisMeasureMissingCause.AgentTooOld, measure.MissingCause);
            Assert.All([check.Errors, quality.Errors], errors =>
                Assert.Equal(!upToDate, errors.Contains("is too old: update it.", StringComparison.Ordinal)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>The steps of a stage run at the same time (ADR-012): the check may end after the function, whose report it must
    /// leave alone. On an agent without the function, a report left by an earlier build must not speak for this one.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task TheCheckOfTheCi_KeepsTheReportOfTheFunction_AndOnlyThatOne(bool upToDate, bool windowsTwin)
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("build-warnings-").FullName;
        try
        {
            var report = Path.Combine(root, ".pipeline-artifacts", "build-evidence", "build-warnings.sarif");
            Directory.CreateDirectory(Path.GetDirectoryName(report)!);
            await File.WriteAllTextAsync(report, Sarif(1), ct);

            var check = await RunStepAsync(root, "ci",
                "Check that this agent reads the build warnings" + (windowsTwin ? " (Windows)" : string.Empty), Agent(upToDate), [], ct);

            Assert.Equal(0, check.ExitCode);
            Assert.Equal(upToDate, File.Exists(report));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>The quality is a run of its own: its agent may be older than the CI's, or newer. An agent older than the
    /// category refuses the report (exit -1), so the publication waits for an agent that knows it, and the reason is said
    /// although the CI's report is there.</summary>
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task TheAgentsOfTheCiAndOfTheQuality_MayNotHaveTheSameAge(bool ciUpToDate, bool qualityUpToDate, bool windowsTwin)
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("build-warnings-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, ".pipeline-build-logs"));
            Directory.CreateDirectory(Path.Combine(root, ".pipeline-artifacts", "build-evidence"));
            var suffix = windowsTwin ? " (Windows)" : string.Empty;
            await RunStepAsync(root, "ci", "Check that this agent reads the build warnings" + suffix, Agent(ciUpToDate), [], ct);
            var stage = Assert.Single(YamlParsingHelper.FlattenJobs(Template("quality")), stage => stage.Name == "Publish build warnings");
            var publish = Assert.Single(stage.Steps, step => step.AnalysisCategory == "build-warnings");
            if (ciUpToDate)
                await File.WriteAllTextAsync(Path.Combine(root, Assert.Single(publish.TargetFiles!)), Sarif(0), ct);
            var agent = Agent(qualityUpToDate);

            var quality = await RunStepAsync(root, "quality", "Run project quality commands" + suffix, agent, [], ct);

            var outputs = new List<string> { ReportVariable(quality.Output)! };
            var stageRuns = ShippedTemplateResolution.Met(stage.Condition, new Dictionary<string, string>(agent) { [ReportVariableName] = outputs[0] });
            Assert.Equal(ciUpToDate, stageRuns);
            Assert.Equal(ciUpToDate && qualityUpToDate, stageRuns && ShippedTemplateResolution.Met(publish.Condition, agent));
            Assert.False(publish.ContinueOnError);
            var log = quality.Errors;
            if (stageRuns)
            {
                var check = await RunStepAsync(root, "quality", "Check that this agent publishes the build warnings" + suffix, agent, [], ct);
                Assert.Equal(0, check.ExitCode);
                log += check.Errors;
                if (ReportVariable(check.Output) is { } value) outputs.Add(value);
            }
            var measure = await GradeAsync(null, [.. outputs.Select(value =>
                JsonSerializer.Serialize(new Dictionary<string, string> { [ReportVariableName] = value }))]);

            var tooOld = !ciUpToDate || !qualityUpToDate;
            Assert.Equal(tooOld ? AnalysisMeasureMissingCause.AgentTooOld : null, measure.MissingCause);
            Assert.Equal(tooOld, log.Contains("is too old: update it.", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private const string ReportVariableName = "APPLICATION_QUALITY_BUILD_WARNINGS_REPORT";

    private static string? ReportVariable(string output) =>
        output.Split('\n').SingleOrDefault(line => line.Contains($"name={ReportVariableName}]", StringComparison.Ordinal))?.Split(']', 2)[1].Trim();

    private static Dictionary<string, string> Agent(bool upToDate) => AgentVariables(upToDate
        ? [AgentCapabilities.PipelineBuild, AgentCapabilities.PipelineFunctions, AgentCapabilities.BuildWarningsFunction]
        : [AgentCapabilities.PipelineBuild, AgentCapabilities.PipelineFunctions]);

    private static Dictionary<string, string> AgentVariables(string[] capabilities)
    {
        var variables = new Dictionary<string, string>();
        PipelineVariableResolver.InjectStageSystemVariables(variables, "Build warnings", new Server
        {
            Name = "zz-agent",
            Hostname = "zz-agent",
            AgentCapabilitiesJson = JsonSerializer.Serialize(capabilities)
        });
        return variables;
    }

    private static string Sarif(int warnings) => JsonSerializer.Serialize(new
    {
        version = "2.1.0",
        runs = new[]
        {
            new
            {
                tool = new { driver = new { name = "MSBuild" } },
                results = Enumerable.Range(1, warnings).Select(number => new
                {
                    ruleId = "CS0168", level = "warning", message = new { text = $"warning {number}" }
                })
            }
        }
    });

    private static PipelineYamlDefinition Template(string name) =>
        YamlParsingHelper.Deserializer.Deserialize<PipelineYamlDefinition>(DeliveryTemplateCatalog.ReadResource($"generic/application-{name}.yaml"))!;

    private static IEnumerable<PipelineStepDefinition> Steps(string template) =>
        YamlParsingHelper.FlattenJobs(Template(template)).SelectMany(stage => stage.Steps);

    /// <summary>Compiles the project with the template's own step, then runs the function its Build warnings stage names, with
    /// the parameters it gives; the content of the report, null when none was written.</summary>
    private static async Task<string?> BuildAndCollectAsync(string root, string options, CancellationToken ct)
    {
        var build = $"dotnet build Demo.csproj --configuration Release {options}; mkdir -p .pipeline-artifacts; echo payload > .pipeline-artifacts/payload";
        var (exitCode, output, errors) = await RunCiStepAsync(root, build, ct);
        Assert.True(exitCode == 0, $"{output}\n{errors}");

        var step = Assert.Single(Steps("ci"), step => step.Function == PipelineBuildFunctions.CollectBuildWarnings.Name);
        var environment = new Dictionary<string, string>
        {
            [PipelineFunctionRequest.WorkspaceVariable] = root,
            [PipelineFunctionVariables.ParametersJson] = JsonSerializer.Serialize(step.With)
        };
        var log = new List<string>();
        var result = await new PipelineFunctionOperationExecutor([new CollectBuildWarningsFunction()]).ExecuteAsync(
            PipelineBuildFunctions.CollectBuildWarnings.Operation, step.Function!, environment, 60,
            (line, _) => { lock (log) log.Add(line); return Task.CompletedTask; }, ct);
        Assert.True(result.ExitCode == 0, string.Join('\n', log));

        var published = Assert.Single(Steps("quality"), candidate => candidate.AnalysisCategory == "build-warnings");
        var report = Path.Combine(root, Assert.Single(published.TargetFiles!));
        return File.Exists(report) ? await File.ReadAllTextAsync(report, ct) : null;
    }

    private static Task<(int ExitCode, string Output, string Errors)> RunCiStepAsync(string root, string commands, CancellationToken ct) =>
        RunStepAsync(root, "ci", "Run project CI commands", [], new() { ["APPLICATION_CI_COMMANDS"] = commands }, ct);

    /// <summary>Runs the shell text of a shipped step; of a "(Windows)" twin, the text it hands to Git's bash.</summary>
    private static async Task<(int ExitCode, string Output, string Errors)> RunStepAsync(
        string root, string template, string name, Dictionary<string, string> agent, Dictionary<string, string> environment, CancellationToken ct)
    {
        var script = Steps(template).Single(step => step.Name == name).Shell!.ReplaceLineEndings("\n");
        if (name.EndsWith("(Windows)", StringComparison.Ordinal))
            script = script.Split("@'\n", 2)[1].Split("\n'@", 2)[0];
        // The engine replaces its own $(NAME) macros before the shell sees the text.
        foreach (var macro in new[] { "NODE_PROJECT", "HAS_FRONTEND", "HAS_BACKEND", "HAS_DATABASE" })
            script = script.Replace($"$(APPLICATION_{macro})", "false", StringComparison.Ordinal);
        foreach (var (key, value) in agent)
            script = script.Replace($"$({key})", value, StringComparison.Ordinal);
        var file = Path.Combine(root, ".step.sh");
        await File.WriteAllTextAsync(file, script + "\n", new UTF8Encoding(false), ct);
        var startInfo = new ProcessStartInfo(
            ExecutableLocator.Require("sh", OperatingSystem.IsWindows() ? @"C:\Program Files\Git\bin\sh.exe" : "/bin/sh"))
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-eu");
        startInfo.ArgumentList.Add(".step.sh");
        foreach (var (key, value) in environment) startInfo.Environment[key] = value;
        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return (process.ExitCode, await output, await errors);
    }

    /// <summary>The measure the shipped quality template's rule gives a report (null: the run published none, only another
    /// category's report).</summary>
    private static async Task<AnalysisGradeMeasureDto> GradeAsync(string? sarif, IReadOnlyList<string>? missingCauseOutputs = null)
    {
        var (_, yaml) = await ShippedTemplateResolution.ResolveWithSnapshotAsync(
            "application-quality", "generic/application-quality.yaml",
            "name: demo-quality\nextends: application-quality@1\ntrigger: manual\nvariables:\n  APPLICATION_PREFIX: demo\n", []);
        var report = new AnalysisReport
        {
            Id = 1,
            Category = sarif is null ? AnalysisCategory.CodeQuality : AnalysisCategory.BuildWarnings,
            Status = AnalysisReportStatus.Passed
        };
        foreach (var finding in sarif is null ? [] : SarifAnalysisParser.Parse(sarif, AnalysisCategory.BuildWarnings))
        {
            report.Occurrences.Add(new AnalysisFindingOccurrence
            {
                AnalysisFinding = new AnalysisFinding { Fingerprint = finding.Fingerprint, Severity = finding.Severity, Status = AnalysisFindingStatus.Open }
            });
        }
        var context = new AnalysisRunContext(1, 2, 3, "main", new string('a', 40), "main", PipelineYaml: yaml,
            MissingCauseOutputs: missingCauseOutputs);
        var evaluation = AnalysisGradeEngine.Evaluate(report, context, new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc));
        return AnalysisGradeEngine.Aggregate([evaluation.SnapshotJson])!.Domains.SelectMany(domain => domain.Measures)
            .Single(measure => measure.Key == RuleKey);
    }
}
