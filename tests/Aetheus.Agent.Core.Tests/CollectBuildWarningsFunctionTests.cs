// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Agent.Core.Functions;
using Aetheus.Agent.Core.Operations;
using Aetheus.Shared.Components.Pipelines;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// ADR-067: the warnings of a project's build, read from the logs its CI kept. Each warning once, with its file and line,
/// a build without warning measured at zero, and a build nobody could read not measured at all.
/// </summary>
public sealed class CollectBuildWarningsFunctionTests : IDisposable
{
    private const string Output = ".pipeline-artifacts/build-evidence/build-warnings.sarif";
    private readonly FunctionTestHarness _harness = new("aetheus-build-warnings");

    public void Dispose() => _harness.Dispose();

    private string Root => _harness.Workspace.Replace('\\', '/');

    private sealed record Found(string Tool, string Code, string? File, int? Line, string Message, string Identity);

    private async Task<(Dictionary<string, string> Variables, IReadOnlyList<Found>? Found)> CollectAsync(params string[] lines)
    {
        _harness.Write("ws/.pipeline-build-logs/ci.out.log", string.Join('\n', lines) + "\n");
        return await CollectAsync();
    }

    private async Task<(Dictionary<string, string> Variables, IReadOnlyList<Found>? Found)> CollectAsync()
    {
        _harness.Log.Clear();
        var environment = new Dictionary<string, string>
        {
            [PipelineFunctionVariables.ParametersJson] = JsonSerializer.Serialize(
                new Dictionary<string, string> { ["logs"] = ".pipeline-build-logs", ["output"] = Output })
        };
        var (result, variables) = await _harness.RunAsync(new CollectBuildWarningsFunction(), environment);
        Assert.Equal(0, result.ExitCode);
        var path = Path.Combine(_harness.Workspace, Output);
        return (variables, File.Exists(path) ? Read(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)) : null);
    }

    private static List<Found> Read(string sarif)
    {
        using var document = JsonDocument.Parse(sarif);
        return document.RootElement.GetProperty("runs").EnumerateArray()
            .SelectMany(run => run.GetProperty("results").EnumerateArray().Select(result => (Run: run, Result: result)))
            .Select(item =>
            {
                Assert.Equal("warning", item.Result.GetProperty("level").GetString());
                var place = item.Result.TryGetProperty("locations", out var locations)
                    ? locations[0].GetProperty("physicalLocation")
                    : (JsonElement?)null;
                return new Found(
                    item.Run.GetProperty("tool").GetProperty("driver").GetProperty("name").GetString()!,
                    item.Result.GetProperty("ruleId").GetString()!,
                    place?.GetProperty("artifactLocation").GetProperty("uri").GetString(),
                    place is { } at && at.TryGetProperty("region", out var region) ? region.GetProperty("startLine").GetInt32() : null,
                    item.Result.GetProperty("message").GetProperty("text").GetString()!,
                    item.Result.GetProperty("partialFingerprints").GetProperty("buildWarning/v1").GetString()!);
            })
            .ToList();
    }

    [Fact]
    public async Task ABuildWithoutWarning_IsMeasuredAtZero()
    {
        var (variables, found) = await CollectAsync("  Demo -> /w/bin/Release/net11.0/Demo.dll", "Build succeeded.", "    0 Warning(s)", "    0 Error(s)");

        Assert.Equal("true", variables["BUILD_WARNINGS_MEASURED"]);
        Assert.Equal("0", variables["BUILD_WARNINGS_COUNT"]);
        Assert.Empty(found!);
    }

    [Fact]
    public async Task AWarningRepeatedInTheSummaryAndPerFramework_IsOneWarning_WithItsFileAndLine()
    {
        var line = $"{Root}/src/Demo/Thing.cs(12,9): warning CS0168: The variable 'x' is declared but never used [{Root}/src/Demo/Demo.csproj";
        var (variables, found) = await CollectAsync(
            line + "::TargetFramework=net10.0]", line + "::TargetFramework=net11.0]", "Build succeeded.", line + "]", "    2 Warning(s)");

        Assert.Equal("1", variables["BUILD_WARNINGS_COUNT"]);
        var warning = Assert.Single(found!);
        Assert.Equal(("MSBuild", "CS0168", "src/Demo/Thing.cs", 12), (warning.Tool, warning.Code, warning.File, warning.Line));
        Assert.Equal("The variable 'x' is declared but never used", warning.Message);
    }

    [Theory]
    // Razor, NuGet (on the project, no line), the .NET SDK's own targets (outside the workspace: the project's), MSBuild's own.
    [InlineData("{0}/src/Demo/Page.razor(3,1): warning RZ10012: Found markup element with unexpected name 'Foo'. [{0}/src/Demo/Demo.csproj]", "RZ10012", "src/Demo/Page.razor", 3)]
    [InlineData("{0}/src/Demo/Demo.csproj : warning NU1903: Package 'X' 1.0.0 has a known high severity vulnerability [{0}/Demo.slnx]", "NU1903", "src/Demo/Demo.csproj", null)]
    [InlineData("/usr/share/dotnet/sdk/11.0.100/Sdks/T.targets(140,5): warning NETSDK1138: Out of support. [{0}/src/Demo/Demo.csproj]", "NETSDK1138", "src/Demo/Demo.csproj", null)]
    [InlineData("MSBUILD : warning MSB4011: Imported twice. [{0}/src/Demo/Demo.csproj]", "MSB4011", "src/Demo/Demo.csproj", null)]
    [InlineData("CSC : warning CS8034: Unable to load the analyzer. [{0}/src/Demo/Demo.csproj]", "CS8034", "src/Demo/Demo.csproj", null)]
    [InlineData("{0}/src/Demo/Demo.csproj(9,5): warning : A message with no code. [{0}/src/Demo/Demo.csproj]", "MSBUILD-WARNING", "src/Demo/Demo.csproj", 9)]
    // A code is any word: the real line of the C# compiler, and a task's own code.
    [InlineData("CSC : warning EnableGenerateDocumentationFile: Set MSBuild property 'GenerateDocumentationFile' to 'true' [{0}/src/Demo/Demo.csproj]", "EnableGenerateDocumentationFile", "src/Demo/Demo.csproj", null)]
    [InlineData("{0}/src/Demo/A.cs(1,2): warning my-rule: Not like this [{0}/src/Demo/Demo.csproj]", "my-rule", "src/Demo/A.cs", 1)]
    // The decorations of a parallel build, of colours and of BuildKit's plain progress.
    [InlineData("     3>{0}/src/Demo/A.cs(1,2): warning CA1822: Mark as static [{0}/src/Demo/Demo.csproj]", "CA1822", "src/Demo/A.cs", 1)]
    [InlineData("\u001b[33m{0}/src/Demo/A.cs(1,2): warning CA1822: Mark as static [{0}/src/Demo/Demo.csproj]\u001b[0m", "CA1822", "src/Demo/A.cs", 1)]
    [InlineData("#14 33.21 /src/src/Demo/Known.cs(4,2): warning CA1822: Mark as static [/src/src/Demo/Demo.csproj]", "CA1822", "src/Demo/Known.cs", 4)]
    public async Task EveryFormOfWarning_IsRead(string line, string code, string file, int? number)
    {
        _harness.Write("ws/src/Demo/Known.cs", "class Known;");
        _harness.Write("ws/src/Demo/Demo.csproj", "<Project />");

        var (_, found) = await CollectAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, line, Root));

        var warning = Assert.Single(found!);
        Assert.Equal((code, file, number), (warning.Code, warning.File, warning.Line));
        Assert.DoesNotContain(Root, warning.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("WARNING: no build command is declared")]
    [InlineData("  passed Demo.Tests.Logs_a_warning : nothing (2ms)")]
    [InlineData("the log said: warning CS0168: quoted by a test")]
    [InlineData("Step(2): warning sign: mind the gap")]
    [InlineData("the build log: a warning Note: nothing to do")]
    public async Task ALineThatOnlySpeaksOfAWarning_IsNotOne(string line)
    {
        var (variables, found) = await CollectAsync(line, "Build succeeded.", "    0 Warning(s)");

        Assert.Equal("0", variables["BUILD_WARNINGS_COUNT"]);
        Assert.Empty(found!);
    }

    [Fact]
    public async Task TheSameWarningOnTwoLines_IsTwo_AndTheIdentityDoesNotFollowTheLine()
    {
        string Line(int number) => $"{Root}/A.cs({number},1): warning CS0168: The variable 'x' is declared but never used [{Root}/A.csproj]";

        var (_, before) = await CollectAsync(Line(4), Line(9));
        var (_, moved) = await CollectAsync(Line(14), Line(19));

        Assert.Equal(2, before!.Select(warning => warning.Identity).Distinct().Count());
        Assert.Equal(before!.Select(warning => warning.Identity), moved!.Select(warning => warning.Identity));
    }

    [Fact]
    public async Task WarningsMsBuildCountedAndNobodyRead_AreReported_NeverZero()
    {
        var (variables, found) = await CollectAsync("Build succeeded.", "    3 Warning(s)");

        Assert.Equal("1", variables["BUILD_WARNINGS_COUNT"]);
        Assert.Equal("build-warnings-unread", Assert.Single(found!).Code);
    }

    public static TheoryData<string> RealBuilds =>
    [
        nameof(RealBuildLogs.Console), nameof(RealBuildLogs.ConsoleFrench), nameof(RealBuildLogs.Quiet),
        nameof(RealBuildLogs.Colours), nameof(RealBuildLogs.Terminal), nameof(RealBuildLogs.TerminalFrench)
    ];

    private string[] RealBuild(string name) =>
        [.. ((string[])typeof(RealBuildLogs).GetField(name)!.GetValue(null)!).Select(line => line.Replace("{ROOT}", Root, StringComparison.Ordinal))];

    [Theory]
    [MemberData(nameof(RealBuilds))]
    public async Task ARealBuildWithTwoWarnings_GivesBoth_WhateverItsLogger(string build)
    {
        var (_, found) = await CollectAsync(RealBuild(build));

        Assert.Equal(["CS0168", "EnableGenerateDocumentationFile"], found!.Select(warning => warning.Code).Order(StringComparer.Ordinal));
        Assert.Contains(found!, warning => warning is { Code: "CS0168", File: "Thing.cs", Line: 4 });
    }

    /// <summary>One of the two lines made unreadable, everywhere it is written: the count still says it.</summary>
    [Theory]
    [MemberData(nameof(RealBuilds))]
    public async Task ARealBuildWithAnUnreadableWarning_SaysSo_BesideTheOneRead(string build)
    {
        var (_, found) = await CollectAsync([.. RealBuild(build).Where(line => !line.Contains("CSC : ", StringComparison.Ordinal))]);

        Assert.Equal(["CS0168", "build-warnings-unread"], found!.Select(warning => warning.Code).Order(StringComparer.Ordinal));
    }

    /// <summary>A readable warning is written twice, where it happens and in the summary: its two lines must not cover for a
    /// warning nobody could read.</summary>
    [Fact]
    public async Task AReadableWarning_DoesNotHideTheOnesMsBuildCountedAndNobodyRead()
    {
        var line = $"{Root}/A.cs(4,1): warning CS0168: The variable 'x' is declared but never used [{Root}/A.csproj]";

        var (_, found) = await CollectAsync(line, "Build succeeded.", line, "    2 Warning(s)");

        Assert.Equal(["CS0168", "build-warnings-unread"], found!.Select(warning => warning.Code).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ACleanSecondBuild_DoesNotHideWhatTheFirstOneCounted()
    {
        var line = $"{Root}/A.cs(4,1): warning CS0168: The variable 'x' is declared but never used [{Root}/A.csproj]";

        var (_, found) = await CollectAsync("Build succeeded.", "    1 Warning(s)", line, "Build succeeded.", line, "    1 Warning(s)");

        Assert.Contains(found!, warning => warning.Code == "build-warnings-unread");
    }

    /// <summary>With forced colours the node comes after the colour: the summary writes the line without a node.</summary>
    [Fact]
    public async Task AColouredLineWithItsNode_IsTheSameWarningAsInTheSummary()
    {
        var line = $"{Root}/A.cs(4,1): warning CS0168: The variable 'x' is declared but never used [{Root}/A.csproj]";

        var (variables, found) = await CollectAsync(
            $"\u001b[33;1m     3>{line}\u001b[0m", "\u001b[32;1mBuild succeeded.\u001b[0m", $"\u001b[33;1m         {line}\u001b[0m",
            "\u001b[33;1m    1 Warning(s)\u001b[0m");

        Assert.Equal("1", variables["BUILD_WARNINGS_COUNT"]);
        Assert.Equal("A.cs", Assert.Single(found!).File);
    }

    [Theory]
    [InlineData("Build succeeded.")]
    [InlineData("Build succeeded in 3s, see the report")]
    [InlineData("0 Warning(s)")]
    public async Task ATextThatOnlySaysItBuilt_IsNotMeasured(string line)
    {
        var (variables, found) = await CollectAsync("deploying", line);

        Assert.Equal("false", variables["BUILD_WARNINGS_MEASURED"]);
        Assert.Null(found);
    }

    [Fact]
    public async Task NpmWarnings_AreOnePerProblem()
    {
        var (_, found) = await CollectAsync(
            "npm warn deprecated glob@7.2.3: Glob versions prior to v9 are no longer supported",
            "npm warn deprecated rimraf@3.0.2: Rimraf versions prior to v4 are no longer supported",
            "npm warn EBADENGINE Unsupported engine {",
            "npm warn EBADENGINE   package: 'x@1.0.0',",
            "npm warn EBADENGINE }",
            "added 212 packages in 4s");

        Assert.Equal(
            ["npm-deprecated", "npm-deprecated", "npm-ebadengine"],
            found!.Select(warning => warning.Code).Order(StringComparer.Ordinal));
        Assert.All(found!, warning => Assert.Equal("npm", warning.Tool));
    }

    [Fact]
    public async Task WithoutALog_NothingIsMeasured_AndAnEarlierReportIsRemoved()
    {
        _harness.Write("ws/" + Output, "{}");

        var (variables, found) = await CollectAsync();

        Assert.Equal("false", variables["BUILD_WARNINGS_MEASURED"]);
        Assert.Equal(string.Empty, variables["BUILD_WARNINGS_COUNT"]);
        Assert.Null(found);
        Assert.Contains(_harness.Log, entry => entry.Line.StartsWith("Build warnings not measured", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ALogWithNoBuild_IsNotMeasured()
    {
        var (variables, found) = await CollectAsync("hello", "make: done");

        Assert.Equal("false", variables["BUILD_WARNINGS_MEASURED"]);
        Assert.Null(found);
    }

    [Fact]
    public async Task ADotnetRepositoryWhoseLogShowsOnlyNpm_IsNotMeasured()
    {
        _harness.Write("ws/src/Demo/Demo.csproj", "<Project />");

        var (variables, found) = await CollectAsync("added 212 packages in 4s");

        Assert.Equal("false", variables["BUILD_WARNINGS_MEASURED"]);
        Assert.Null(found);
    }
}
