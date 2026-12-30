// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Agent.Core.Executors;
using Aetheus.Agent.Core.Functions;
using Aetheus.Shared.Components.Pipelines;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// User decision 2026-12-21: a security whose desktop runtime check could not run (its Windows CI skipped for lack of a
/// Windows agent) publishes its grade at best B, with the reason, under its own ANALYSIS_SECURITY_GRADE. Run through the
/// real executor: the named output and the declared reason output are checked by it.
/// </summary>
public sealed class CapAnalysisGradeFunctionTests : IDisposable
{
    private const string Reason = "a check of the gate did not run";
    private readonly FunctionTestHarness _harness = new("aetheus-cap-grade");

    public void Dispose() => _harness.Dispose();

    private Task<(ExecutorResult Result, Dictionary<string, string> Variables)> RunAsync(
        string gateGrade, string cap = "B", string reason = Reason) =>
        RunWithAsync(gateGrade, new Dictionary<string, string> { ["variable"] = "ANALYSIS_SECURITY_GRADE", ["cap"] = cap, ["reason"] = reason });

    private async Task<(ExecutorResult Result, Dictionary<string, string> Variables)> RunWithAsync(
        string gateGrade, Dictionary<string, string> parameters)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ANALYSIS_SECURITY_GRADE"] = gateGrade,
            [PipelineFunctionVariables.ParametersJson] = JsonSerializer.Serialize(parameters)
        };
        return await _harness.RunAsync(new CapAnalysisGradeFunction(), env);
    }

    [Theory]
    [InlineData("A", "B")]
    [InlineData("B", "B")]
    [InlineData("C", "C")]
    [InlineData("F", "F")]
    public async Task TheGateGrade_IsPublishedAtBestTheCap_WithTheReason(string gate, string expected)
    {
        var (result, published) = await RunAsync(gate);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, published["ANALYSIS_SECURITY_GRADE"]);
        Assert.Equal(Reason, published["ANALYSIS_GRADE_CAP_REASON"]);
        Assert.Contains(_harness.Log, entry => entry.Line.Contains(Reason, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("")]
    public async Task NoGateGrade_IsNeverTurnedIntoOne(string gate)
    {
        var (result, published) = await RunAsync(gate);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("none", published["ANALYSIS_SECURITY_GRADE"]);
    }

    [Theory]
    [InlineData("G", Reason)]
    [InlineData("B", "")]
    public async Task ACapThatIsNotAGrade_OrWithoutReason_FailsTheStep(string cap, string reason)
    {
        var (result, _) = await RunAsync("A", cap, reason);

        Assert.NotEqual(0, result.ExitCode);
    }

    /// <summary>The grade the security run stores is its scan's own letter, so the run itself says that the desktop runtime
    /// check was not done: a run warning the front knows by its code, with its English sentence.</summary>
    [Fact]
    public async Task ADesktopRuntimeCheckNotDone_IsAWarningOfTheRun_TheFrontCanTranslate()
    {
        var (result, published) = await RunAsync("A", reason: "desktop-runtime-check-not-done");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("B", published["ANALYSIS_SECURITY_GRADE"]);
        Assert.Equal("DesktopRuntimeCheckNotDone", published["RUN_WARNING_CODE"]);
        Assert.Contains(".NET runtime", published["RUN_WARNING"], StringComparison.Ordinal);
        Assert.Contains("not done", published["RUN_WARNING"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFreeReason_IsAWarningOfTheRunAsItIs()
    {
        var (_, published) = await RunAsync("A");

        Assert.Contains(Reason, published["RUN_WARNING"], StringComparison.Ordinal);
        Assert.Equal(string.Empty, published["RUN_WARNING_CODE"]);
    }
}
